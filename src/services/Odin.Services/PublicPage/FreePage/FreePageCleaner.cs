#nullable enable

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Odin.Services.PublicPage.FreePage;

/// <param name="Html">The page to publish; null when it can't be cleaned, and nothing may be published</param>
/// <param name="Problem">Why not</param>
/// <param name="Dropped">What was left out, with how many times, for the log</param>
public sealed record CleanedFreePage(string? Html, string? Problem, IReadOnlyList<string> Dropped);

/// <summary>
/// Cleans a free page: a homepage that is one HTML document of the owner's own making (#2433). The page has no script,
/// and loads nothing but its own files, so no one can put a tracker in it, the owner's helpers included.
/// </summary>
/// <remarks>
/// Only what is listed here passes: elements, attributes, and the schemes of links. The document is parsed, and a new
/// one is written from what is kept; no part of the source is copied as markup. In what is written, a <c>&lt;</c> only
/// ever starts a tag this class wrote, except in CSS, where <see cref="CssTokenizer"/> sees to it.
/// </remarks>
public sealed partial class FreePageCleaner
{
    /// <summary>
    /// The biggest document. The finished page is stored whole in one KeyValue row, which holds 1 MiB, and it grows as
    /// file names become addresses.
    /// </summary>
    public const int MaxDocumentBytes = 512 * 1024;

    // A <b> left open is opened again in every paragraph after it. The standard has it so, and a few hundred of them
    // before thousands of paragraphs would fill the memory. No other document of this size comes near this much.
    private const int MaxParserBytes = 256 * 1024 * 1024;

    private const int MaxDroppedKinds = 40;

    // A tag that isn't listed goes, and what is in it stays, cleaned as the rest is
    private static readonly FrozenSet<string> Elements = Set(
        "main header footer nav section article aside address hgroup search div span " +
        "p h1 h2 h3 h4 h5 h6 br hr wbr pre blockquote " +
        "a em strong b i u s del ins mark small sub sup abbr cite code kbd samp var q dfn time data bdi bdo ruby rt rp " +
        "ul ol menu li dl dt dd figure figcaption picture source img details summary " +
        "table caption colgroup col thead tbody tfoot tr th td");

    private static readonly FrozenSet<string> VoidElements = Set("br hr wbr img source col");

    // What is in these isn't for the reader: it goes with the tag. (Of noscript it is: here no script runs.)
    private static readonly FrozenSet<string> DroppedWithContent = Set(
        "script template iframe frame frameset noframes object embed applet noembed xmp plaintext listing textarea select " +
        "datalist dialog canvas video audio map title");

    // On any element: one that means nothing on it does nothing. The ones that name an address, or can, aren't here:
    // CleanAttribute has a rule for each.
    private static readonly FrozenSet<string> Attributes = Set(
        "class id lang dir role title hidden translate tabindex alt width height sizes media type loading decoding hreflang " +
        "start reversed value open name datetime border span colspan rowspan headers scope abbr " +
        // svg: where and how big
        "x y x1 y1 x2 y2 cx cy r rx ry fx fy fr dx dy d points pathlength viewbox preserveaspectratio " +
        "transform gradienttransform gradientunits spreadmethod offset patternunits patterncontentunits patterntransform " +
        "systemlanguage clippathunits maskunits maskcontentunits mask-type markerunits markerwidth markerheight refx refy orient " +
        "rotate textlength lengthadjust startoffset method spacing side version " +
        // svg: how it looks
        "fill-opacity fill-rule stroke-width stroke-opacity stroke-linecap stroke-linejoin stroke-miterlimit " +
        "stroke-dasharray stroke-dashoffset opacity color display visibility overflow clip-rule " +
        "paint-order vector-effect shape-rendering text-rendering image-rendering " +
        "color-interpolation color-interpolation-filters stop-color stop-opacity flood-color flood-opacity lighting-color " +
        "mix-blend-mode isolation pointer-events transform-origin transform-box " +
        "font-family font-size font-style font-weight font-variant font-stretch font-size-adjust text-anchor " +
        "text-decoration letter-spacing word-spacing dominant-baseline alignment-baseline baseline-shift writing-mode direction " +
        // svg: filters
        "in in2 result mode operator values tablevalues slope intercept amplitude exponent k1 k2 k3 k4 order " +
        "kernelmatrix divisor bias targetx targety edgemode kernelunitlength preservealpha surfacescale diffuseconstant " +
        "specularconstant specularexponent limitingconeangle pointsatx pointsaty pointsatz z azimuth elevation scale " +
        "xchannelselector ychannelselector stddeviation radius basefrequency numoctaves seed stitchtiles filterunits primitiveunits");

    // No foreignObject (HTML inside), script, or animate and set (they can change an address after it was checked).
    private static readonly FrozenSet<string> SvgElements = Set(
        "svg g switch defs symbol use path rect circle ellipse line polyline polygon text tspan textpath image a title desc style " +
        "lineargradient radialgradient stop pattern clippath mask marker filter " +
        "feblend fecolormatrix fecomponenttransfer fecomposite feconvolvematrix fediffuselighting fedisplacementmap " +
        "fedistantlight fedropshadow feflood fefunca fefuncb fefuncg fefuncr fegaussianblur feimage femerge femergenode " +
        "femorphology feoffset fepointlight fespecularlighting fespotlight fetile feturbulence");

    private static readonly FrozenSet<string> LinkSchemes = Set("http https mailto tel");
    private static readonly FrozenSet<string> WebSchemes = Set("http https");

    private static readonly FrozenSet<string> MetaNames = Set("viewport description robots theme-color");

    private static readonly FrozenSet<string> OpenGraphNames = Set(
        "og:title og:type og:description og:site_name og:locale og:locale:alternate og:determiner og:url " +
        "og:image og:image:url og:image:secure_url og:image:type og:image:width og:image:height og:image:alt");

    private static readonly FrozenSet<string> OpenGraphImages = Set("og:image og:image:url og:image:secure_url");

    private readonly FreePageFiles _files;
    private readonly string _origin;
    private readonly CssCleaner _css;
    private readonly Dictionary<string, int> _dropped = new();

    private readonly StringBuilder _head = new();
    private readonly StringBuilder _body = new();
    private string? _title;
    private string? _canonical;

    private FreePageCleaner(FreePageFiles files, string domain)
    {
        _files = files;
        _origin = $"https://{domain}";
        _css = new CssCleaner(files, Dropped);
    }

    /// <summary>
    /// The page as it may be published. Never throws for what a document holds: one that takes too much to read, or
    /// grows too big, comes back as a problem.
    /// </summary>
    /// <param name="html">The owner's document, at most <see cref="MaxDocumentBytes"/></param>
    /// <param name="files">The files it may show</param>
    /// <param name="domain">The identity's domain, for the canonical link and the title of a page that has none</param>
    public static CleanedFreePage Clean(string html, FreePageFiles files, string domain)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var parser = new HtmlParser(new HtmlParserOptions
        {
            // as a browser reads it under the page's policy
            IsScripting = false,
            OnToken = (_, _) =>
            {
                if (GC.GetAllocatedBytesForCurrentThread() - before > MaxParserBytes)
                {
                    throw new TooTangledException();
                }
            }
        });

        IDocument document;
        try
        {
            // The page is sent with this doctype, so it is read with it: a browser reads some tags differently without.
            // One the document has itself comes second then, and says nothing.
            document = parser.ParseDocument("<!DOCTYPE html>" + html.TrimStart('\ufeff'));
        }
        catch (TooTangledException)
        {
            return new CleanedFreePage(null, "too many tags in the document are left open", []);
        }

        using var read = document;
        var cleaner = new FreePageCleaner(files, domain);
        var page = cleaner.Write(read, domain);
        return Encoding.UTF8.GetByteCount(page) > FreePageStore.MaxPageBytes
            ? new CleanedFreePage(null, $"the finished page is over {FreePageStore.MaxPageBytes} bytes", cleaner.DroppedList())
            : new CleanedFreePage(page, null, cleaner.DroppedList());
    }

    private sealed class TooTangledException : Exception;

    private string Write(IDocument document, string domain)
    {
        foreach (var element in document.Head!.Children)
        {
            WriteElement(element);
        }

        WriteChildren(document.Body!);

        var page = new StringBuilder(_head.Length + _body.Length + 500);
        page.Append("<!DOCTYPE html>\n<html").Append(AttributesOf(document.DocumentElement)).Append(">\n<head>\n<meta charset=\"utf-8\">\n");
        page.Append("<title>").Append(EscapeText(_title ?? domain)).Append("</title>\n");
        page.Append("<link rel=\"canonical\" href=\"").Append(Escape(_canonical ?? $"{_origin}/")).Append("\">\n");
        page.Append(_head);
        page.Append("</head>\n<body").Append(AttributesOf(document.Body!)).Append('>').Append(_body).Append("</body></html>");
        return page.ToString();
    }

    //
    // Elements
    //

    private void WriteChildren(INode parent)
    {
        foreach (var child in parent.ChildNodes)
        {
            if (child is IElement element)
            {
                WriteElement(element);
            }
            else if (child is IText text)
            {
                _body.Append(EscapeText(text.Data));
            }
        }
    }

    private void WriteElement(IElement element)
    {
        var name = element.LocalName;
        if (element.NamespaceUri != NamespaceNames.HtmlUri)
        {
            WriteSvgElement(element);
            return;
        }

        switch (name)
        {
            case "title" when _title == null:
                var title = element.TextContent.Trim();
                _title = title.Length > 0 ? title : null;
                return;
            case "meta":
                WriteMeta(element);
                return;
            case "link":
                ReadLink(element);
                return;
            case "style":
                WriteStyle(element);
                return;
        }

        if (!Elements.Contains(name))
        {
            Dropped($"<{name}>");
            if (!DroppedWithContent.Contains(name))
            {
                WriteChildren(element);
            }

            return;
        }

        _body.Append('<').Append(name).Append(AttributesOf(element)).Append('>');
        if (name == "pre")
        {
            // a browser leaves out the first line break in it
            _body.Append('\n');
        }

        WriteChildren(element);
        if (!VoidElements.Contains(name))
        {
            _body.Append("</").Append(name).Append('>');
        }
    }

    /// <summary>
    /// Inside an svg only elements of svg may be written: most of HTML's would end it, and what follows would be read
    /// as something else.
    /// </summary>
    private void WriteSvgElement(IElement element)
    {
        var name = element.LocalName;
        if (element.NamespaceUri != NamespaceNames.SvgUri || !SvgElements.Contains(name))
        {
            Dropped($"<{name}>");
            return;
        }

        if (name == "style")
        {
            WriteStyle(element);
            return;
        }

        _body.Append('<').Append(name).Append(AttributesOf(element)).Append('>');
        if (name is "title" or "desc")
        {
            // the two that may hold HTML
            _body.Append(EscapeText(element.TextContent));
        }
        else
        {
            WriteChildren(element);
        }

        _body.Append("</").Append(name).Append('>');
    }

    /// <summary>
    /// All styles go in the head, an svg's too, in the order of the document: they hold for the whole page wherever
    /// they stand, and there a browser reads them as nothing but CSS.
    /// </summary>
    private void WriteStyle(IElement element)
    {
        var type = Value(element, "type").Trim();
        if (type.Length > 0 && !type.Equals("text/css", StringComparison.OrdinalIgnoreCase))
        {
            Dropped("<style> that isn't css");
            return;
        }

        _head.Append("<style").Append(AttributesOf(element)).Append('>').Append(_css.Clean(element.TextContent)).Append("</style>\n");
    }

    private void WriteMeta(IElement element)
    {
        var name = Value(element, "name").Trim().ToLowerInvariant();
        var content = Value(element, "content");
        if (MetaNames.Contains(name))
        {
            var media = Value(element, "media");
            AppendMeta("name", name, content, name == "theme-color" && media.Length > 0 ? media : null);
            return;
        }

        var property = Value(element, "property").Trim().ToLowerInvariant();
        if (OpenGraphNames.Contains(property))
        {
            var kept = OpenGraphImages.Contains(property) ? _files.Find(content) is { } address ? _origin + address : null
                : property == "og:url" ? Link(content, WebSchemes)
                : content;
            if (kept != null)
            {
                AppendMeta("property", property, kept);
                return;
            }

            Dropped($"{property} {content}");
            return;
        }

        // the page is always written as utf-8, and says so
        if (Value(element, "charset").Length == 0)
        {
            Dropped($"<meta {name}{property}{Value(element, "http-equiv")}>");
        }
    }

    private void AppendMeta(string key, string name, string content, string? media = null)
    {
        _head.Append("<meta ").Append(key).Append("=\"").Append(name).Append("\" content=\"").Append(Escape(content)).Append('"');
        if (media != null)
        {
            _head.Append(" media=\"").Append(Escape(media)).Append('"');
        }

        _head.Append(">\n");
    }

    /// <summary>Of all links in the head only the canonical one is kept: it is read, never loaded</summary>
    private void ReadLink(IElement element)
    {
        var rel = Value(element, "rel").Trim();
        var href = Link(Value(element, "href"), WebSchemes);
        if (rel.Equals("canonical", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(href))
        {
            _canonical ??= href;
            return;
        }

        Dropped($"<link {rel}>");
    }

    /// <summary>
    /// Whether an svg on its own, written into an address, is one the rules for the page's own svgs leave nothing out of.
    /// It can't have a style element or a link either, nor a doctype or an instruction, and has to be well-formed.
    /// </summary>
    internal static bool IsCleanSvg(string xml)
    {
        var rules = new FreePageCleaner(FreePageFiles.InsideAnAddress, "");
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            while (reader.Read())
            {
                var isKept = reader.NodeType switch
                {
                    XmlNodeType.Element => reader.NamespaceURI == "http://www.w3.org/2000/svg" &&
                                           SvgElements.Contains(reader.LocalName) && reader.LocalName.ToLowerInvariant() is not ("style" or "a") &&
                                           rules.AreAttributesClean(reader),
                    XmlNodeType.XmlDeclaration => (reader.GetAttribute("encoding") ?? "utf-8").Equals("utf-8", StringComparison.OrdinalIgnoreCase),
                    XmlNodeType.ProcessingInstruction => false,
                    _ => true
                };
                if (!isKept)
                {
                    return false;
                }
            }

            return rules._dropped.Count == 0;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private bool AreAttributesClean(XmlReader reader)
    {
        var element = reader.LocalName;
        while (reader.MoveToNextAttribute())
        {
            var isPlain = reader.Name is "xmlns" or "xml:space" or "xml:lang" || reader.Prefix == "xmlns";
            if (!isPlain && CleanAttribute(element, reader.Name, reader.Value) == null)
            {
                return false;
            }
        }

        return true;
    }

    //
    // Attributes
    //

    /// <summary>The attributes to keep, each with a space before it</summary>
    private string AttributesOf(IElement element)
    {
        var output = new StringBuilder();
        foreach (var attribute in element.Attributes)
        {
            var name = attribute.Name;
            if (name == "rel")
            {
                continue;
            }

            var kept = CleanAttribute(element.LocalName, name, attribute.Value);
            if (kept != null)
            {
                Append(name, kept);
            }
            else if (!name.StartsWith("xmlns", StringComparison.Ordinal))
            {
                // (an xmlns says nothing in HTML, and every drawing program writes a few)
                Dropped($"{name} on <{element.LocalName}>");
            }
        }

        if (element.LocalName == "a")
        {
            // Of what rel can say only opener does anything here, and noopener wins over it
            IEnumerable<string> rel = Value(element, "rel").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            rel = OpensTab(Value(element, "target")) ? rel.Union(["noopener", "noreferrer"]) : rel;
            if (rel.Any())
            {
                Append("rel", string.Join(' ', rel));
            }
        }

        return output.ToString();

        void Append(string name, string value) => output.Append(' ').Append(name).Append("=\"").Append(Escape(value)).Append('"');
    }

    /// <summary>The value to write for an attribute, or null to leave it out</summary>
    private string? CleanAttribute(string element, string name, string value) => name switch
    {
        "style" or "fill" or "stroke" or "filter" or "clip-path" or "mask" or "marker-start" or "marker-mid" or "marker-end" =>
            _css.Clean(value),
        "src" => FileAddress(value),
        "srcset" => SourceSet(value),
        "href" or "xlink:href" => element switch
        {
            "a" => _files.Find(value) ?? Link(value, LinkSchemes),
            "image" or "feImage" => FileAddress(value),
            _ => PartOfThePage(value)
        },
        "target" => OpensTab(value) ? "_blank" : null,
        _ => Attributes.Contains(name) || AriaOrDataAttribute().IsMatch(name) ? value : null
    };

    private static bool OpensTab(string target) => target.Trim().Equals("_blank", StringComparison.OrdinalIgnoreCase);

    private string? FileAddress(string value)
    {
        var address = _files.Find(value);
        if (address == null)
        {
            Dropped($"address {value}");
        }

        return address;
    }

    private static string? PartOfThePage(string value)
    {
        value = FreePageFiles.AsTheBrowserReads(value);
        return value.StartsWith('#') ? value : null;
    }

    /// <summary>
    /// Where a visitor goes with a click: another site, a mail or phone app, or an address of this site
    /// (<c>/posts</c>, <c>#prices</c>)
    /// </summary>
    private static string? Link(string value, FrozenSet<string> schemes)
    {
        value = FreePageFiles.AsTheBrowserReads(value);
        var scheme = Scheme().Match(value);
        return !scheme.Success || schemes.Contains(scheme.Groups[1].Value) ? value : null;
    }

    /// <summary>The candidates of a srcset that are files of the page. A file with a comma in its name can't be in one.</summary>
    private string? SourceSet(string value)
    {
        var kept = new List<string>();
        foreach (var candidate in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // the name, and for which size it is
            var parts = candidate.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (FileAddress(parts[0]) is { } address)
            {
                kept.Add(string.Join(' ', [address, .. parts[1..]]));
            }
        }

        return kept.Count > 0 ? string.Join(", ", kept) : null;
    }

    //
    // Text
    //

    private static string Value(IElement element, string attribute) => element.GetAttribute(attribute) ?? "";

    private static string Escape(string value) => EscapeText(value).Replace("\"", "&quot;");

    private static string EscapeText(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    //
    // What was left out
    //

    private void Dropped(string what)
    {
        what = Controls().Replace(what, " ");
        if (what.Length > 80)
        {
            what = what[..80] + "...";
        }

        if (_dropped.ContainsKey(what) || _dropped.Count < MaxDroppedKinds)
        {
            _dropped[what] = _dropped.GetValueOrDefault(what) + 1;
        }
    }

    private List<string> DroppedList() => _dropped.Select(d => d.Value == 1 ? d.Key : $"{d.Key} x{d.Value}").ToList();

    internal static FrozenSet<string> Set(string names) =>
        names.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(aria-[a-z]+|data-[a-z0-9-]+)\z")]
    private static partial Regex AriaOrDataAttribute();

    [GeneratedRegex(@"^([a-zA-Z][a-zA-Z0-9+.\-]*):")]
    private static partial Regex Scheme();

    [GeneratedRegex(@"[\x00-\x1F\x7F\x85\u2028\u2029]+")]
    private static partial Regex Controls();
}
