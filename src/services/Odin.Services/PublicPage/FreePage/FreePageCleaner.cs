#nullable enable

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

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
/// one is written from what is kept; no part of the source is copied as markup, so it can't matter where a browser and
/// this parser read broken markup differently. In what is written, a <c>&lt;</c> only ever starts a tag this class
/// wrote, except in CSS, where <see cref="CssTokenizer"/> sees to it.
/// </remarks>
public sealed partial class FreePageCleaner
{
    /// <summary>
    /// The biggest document. The finished page is stored whole in one KeyValue row, which holds 1 MiB, and it grows as
    /// file names become addresses.
    /// </summary>
    public const int MaxDocumentBytes = 512 * 1024;

    /// <summary>What a KeyValue row holds</summary>
    public const int MaxPageBytes = 1024 * 1024;

    // Without a limit, HtmlAgilityPack takes minutes over a document of nothing but <div>
    private const int MaxNesting = 200;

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
        "datalist dialog canvas video audio map math title");

    private static readonly FrozenSet<string> GlobalAttributes = Set("class id lang dir role title hidden translate tabindex");

    private static readonly FrozenDictionary<string, FrozenSet<string>> ElementAttributes = new Dictionary<string, FrozenSet<string>>
    {
        ["a"] = Set("href hreflang target rel"),
        ["img"] = Set("src srcset sizes alt width height loading decoding"),
        ["source"] = Set("srcset sizes media type width height"),
        ["ol"] = Set("start reversed type"),
        ["li"] = Set("value"),
        ["details"] = Set("open name"),
        ["time"] = Set("datetime"),
        ["del"] = Set("datetime"),
        ["ins"] = Set("datetime"),
        ["data"] = Set("value"),
        ["table"] = Set("border"),
        ["col"] = Set("span"),
        ["colgroup"] = Set("span"),
        ["th"] = Set("colspan rowspan headers scope abbr"),
        ["td"] = Set("colspan rowspan headers"),
        ["style"] = Set("media")
    }.ToFrozenDictionary();

    // Names in lower case, as the parser gives them; a browser puts linearGradient and viewBox back as it reads.
    // No foreignObject (HTML inside), script, or animate and set (they can change an address after it was checked).
    private static readonly FrozenSet<string> SvgElements = Set(
        "svg g defs symbol use path rect circle ellipse line polyline polygon text tspan textpath image a title desc style " +
        "lineargradient radialgradient stop pattern clippath mask marker filter " +
        "feblend fecolormatrix fecomponenttransfer fecomposite feconvolvematrix fediffuselighting fedisplacementmap " +
        "fedistantlight fedropshadow feflood fefunca fefuncb fefuncg fefuncr fegaussianblur feimage femerge femergenode " +
        "femorphology feoffset fepointlight fespecularlighting fespotlight fetile feturbulence");

    // Cleaned as values of CSS, since many of them take a url()
    private static readonly FrozenSet<string> SvgAttributes = Set(
        // where and how big
        "x y x1 y1 x2 y2 cx cy r rx ry fx fy fr dx dy width height d points pathlength viewbox preserveaspectratio " +
        "transform gradienttransform gradientunits spreadmethod offset patternunits patterncontentunits patterntransform " +
        "clippathunits maskunits maskcontentunits mask-type markerunits markerwidth markerheight refx refy orient " +
        "rotate textlength lengthadjust startoffset method spacing side version " +
        // how it looks
        "fill fill-opacity fill-rule stroke stroke-width stroke-opacity stroke-linecap stroke-linejoin stroke-miterlimit " +
        "stroke-dasharray stroke-dashoffset opacity color display visibility overflow clip-path clip-rule mask filter " +
        "marker-start marker-mid marker-end paint-order vector-effect shape-rendering text-rendering image-rendering " +
        "color-interpolation color-interpolation-filters stop-color stop-opacity flood-color flood-opacity lighting-color " +
        "mix-blend-mode isolation pointer-events transform-origin transform-box " +
        "font-family font-size font-style font-weight font-variant font-stretch font-size-adjust text-anchor " +
        "text-decoration letter-spacing word-spacing dominant-baseline alignment-baseline baseline-shift writing-mode direction " +
        // filters
        "in in2 result mode operator values type tablevalues slope intercept amplitude exponent k1 k2 k3 k4 order " +
        "kernelmatrix divisor bias targetx targety edgemode kernelunitlength preservealpha surfacescale diffuseconstant " +
        "specularconstant specularexponent limitingconeangle pointsatx pointsaty pointsatz z azimuth elevation scale " +
        "xchannelselector ychannelselector stddeviation radius basefrequency numoctaves seed stitchtiles filterunits primitiveunits");

    private static readonly FrozenSet<string> SvgAddressAttributes = Set("href xlink:href");
    private static readonly FrozenSet<string> SvgImages = Set("image feimage");

    private static readonly FrozenSet<string> LinkSchemes = Set("http https mailto tel");
    private static readonly FrozenSet<string> WebSchemes = Set("http https");

    // Any other name would open a tab of its own too
    private static readonly FrozenSet<string> LinkTargets = Set("_blank _self");

    private static readonly FrozenSet<string> LinkRelations = Set(
        "alternate author bookmark external help license me next nofollow noopener noreferrer prev privacy-policy search " +
        "tag terms-of-service ugc sponsored");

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
    private string? _htmlAttributes;
    private string? _bodyAttributes;
    private string? _title;
    private string? _canonical;

    private FreePageCleaner(FreePageFiles files, string domain)
    {
        _files = files;
        _origin = $"https://{domain}";
        _css = new CssCleaner(files, Dropped);
    }

    /// <summary>
    /// The page as it may be published. Never throws for what a document holds: one that is too big or nested too
    /// deeply comes back as a problem.
    /// </summary>
    /// <param name="html">The owner's document</param>
    /// <param name="files">The files it may show</param>
    /// <param name="domain">The identity's domain, for the canonical link and the title of a page that has none</param>
    public static CleanedFreePage Clean(string html, FreePageFiles files, string domain)
    {
        if (Encoding.UTF8.GetByteCount(html) > MaxDocumentBytes)
        {
            return new CleanedFreePage(null, $"the document is over {MaxDocumentBytes} bytes", []);
        }

        var document = new HtmlDocument { OptionMaxNestedChildNodes = MaxNesting };
        try
        {
            document.LoadHtml(html.TrimStart('\ufeff'));
        }
        catch (Exception e)
        {
            // it has no exception of its own for the nesting
            return new CleanedFreePage(null, e.Message, []);
        }

        var cleaner = new FreePageCleaner(files, domain);
        cleaner.WriteChildren(document.DocumentNode, inSvg: false);
        var page = cleaner.Assemble(domain);
        return Encoding.UTF8.GetByteCount(page) > MaxPageBytes
            ? new CleanedFreePage(null, $"the finished page is over {MaxPageBytes} bytes", cleaner.DroppedList())
            : new CleanedFreePage(page, null, cleaner.DroppedList());
    }

    private string Assemble(string domain)
    {
        var page = new StringBuilder(_head.Length + _body.Length + 500);
        page.Append("<!DOCTYPE html>\n<html").Append(_htmlAttributes).Append(">\n<head>\n<meta charset=\"utf-8\">\n");
        page.Append("<title>").Append(_title ?? Escape(domain)).Append("</title>\n");
        page.Append("<link rel=\"canonical\" href=\"").Append(Escape(_canonical ?? $"{_origin}/")).Append("\">\n");
        page.Append(_head);
        page.Append("</head>\n<body").Append(_bodyAttributes).Append('>').Append(_body).Append("</body>\n</html>\n");
        return page.ToString();
    }

    //
    // Elements
    //

    private void WriteChildren(HtmlNode parent, bool inSvg)
    {
        var isOutsideBody = parent.Name is "#document" or "html" or "head";
        foreach (var child in parent.ChildNodes)
        {
            switch (child)
            {
                // blank lines between <html>, <head> and <body> aren't part of the page
                case HtmlTextNode text when !isOutsideBody || !string.IsNullOrWhiteSpace(text.Text):
                    AppendText(_body, text.Text);
                    break;
                case HtmlTextNode:
                case HtmlCommentNode:
                    break;
                default:
                    WriteElement(child, inSvg);
                    break;
            }
        }
    }

    private void WriteElement(HtmlNode node, bool inSvg)
    {
        var name = node.Name;
        if (inSvg)
        {
            WriteSvgElement(node, name);
            return;
        }

        switch (name)
        {
            case "html":
                _htmlAttributes ??= Attributes(node, name, inSvg: false);
                WriteChildren(node, inSvg: false);
                return;
            case "head":
                WriteChildren(node, inSvg: false);
                return;
            case "body":
                _bodyAttributes ??= Attributes(node, name, inSvg: false);
                WriteChildren(node, inSvg: false);
                return;
            case "title" when _title == null:
                var title = TextOf(node);
                _title = title.Length > 0 ? title : null;
                return;
            case "meta":
                WriteMeta(node);
                return;
            case "link":
                ReadLink(node);
                return;
            case "style":
                WriteStyle(node, _body.Length == 0 ? _head : _body, inSvg: false);
                return;
            case "svg":
                WriteSvgElement(node, name);
                return;
        }

        if (DroppedWithContent.Contains(name))
        {
            Dropped($"<{name}>");
            return;
        }

        if (!Elements.Contains(name))
        {
            Dropped($"<{name}>");
            WriteChildren(node, inSvg: false);
            return;
        }

        _body.Append('<').Append(name).Append(Attributes(node, name, inSvg: false)).Append('>');
        WriteChildren(node, inSvg: false);

        if (!VoidElements.Contains(name))
        {
            _body.Append("</").Append(name).Append('>');
        }
    }

    /// <summary>
    /// Inside an svg only elements of svg may be written: most of HTML's would end it, and what follows would be read
    /// as something else.
    /// </summary>
    private void WriteSvgElement(HtmlNode node, string name)
    {
        if (!SvgElements.Contains(name))
        {
            Dropped($"<{name}> in an svg");
            return;
        }

        if (name == "style")
        {
            WriteStyle(node, _body, inSvg: true);
            return;
        }

        _body.Append('<').Append(name).Append(Attributes(node, name, inSvg: true)).Append('>');
        if (name is "title" or "desc")
        {
            _body.Append(TextOf(node));
        }
        else
        {
            WriteChildren(node, inSvg: true);
        }

        _body.Append("</").Append(name).Append('>');
    }

    private void WriteStyle(HtmlNode node, StringBuilder output, bool inSvg)
    {
        var type = Value(node, "type").Trim();
        if (type.Length > 0 && !type.Equals("text/css", StringComparison.OrdinalIgnoreCase))
        {
            Dropped("<style> that isn't css");
            return;
        }

        var css = node.InnerHtml;
        if (inSvg)
        {
            // there a browser reads the text as any other: with entities, and perhaps in a CDATA section
            css = WebUtility.HtmlDecode(css.Replace("<![CDATA[", "").Replace("]]>", ""));
        }

        output.Append("<style").Append(Attributes(node, "style", inSvg: false)).Append('>');
        output.Append(_css.CleanStylesheet(css));
        output.Append("</style>").Append(output == _head ? "\n" : "");
    }

    private void WriteMeta(HtmlNode node)
    {
        var name = Value(node, "name").Trim().ToLowerInvariant();
        var content = Value(node, "content");
        if (MetaNames.Contains(name))
        {
            var media = Value(node, "media");
            AppendMeta("name", name, content, name == "theme-color" && media.Length > 0 ? media : null);
            return;
        }

        var property = Value(node, "property").Trim().ToLowerInvariant();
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
        if (Value(node, "charset").Length == 0)
        {
            Dropped($"<meta {name}{property}{Value(node, "http-equiv")}>");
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
    private void ReadLink(HtmlNode node)
    {
        var rel = Value(node, "rel").Trim();
        var href = Link(Value(node, "href"), WebSchemes);
        if (rel.Equals("canonical", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(href))
        {
            _canonical ??= href;
            return;
        }

        Dropped($"<link {rel}>");
    }

    //
    // Attributes
    //

    /// <summary>The attributes to keep, each with a space before it</summary>
    private string Attributes(HtmlNode node, string element, bool inSvg)
    {
        var output = new StringBuilder();
        var seen = new HashSet<string>();
        var opensTab = false;
        var relations = "";
        foreach (var attribute in node.Attributes)
        {
            var name = attribute.Name;
            // As in a browser, the first of a name counts
            if (!seen.Add(name))
            {
                continue;
            }

            var value = Decode(attribute.Value);
            if (element == "a" && name == "rel")
            {
                relations = value;
                continue;
            }

            if (element == "a" && name == "target")
            {
                value = value.Trim().ToLowerInvariant();
                opensTab = value == "_blank";
            }

            var kept = CleanAttribute(element, name, value, inSvg);
            if (kept == null)
            {
                // an xmlns says nothing in HTML, and every drawing program writes a few
                if (!name.StartsWith("xmlns", StringComparison.Ordinal))
                {
                    Dropped($"{name} on <{element}>");
                }

                continue;
            }

            output.Append(' ').Append(name).Append("=\"").Append(Escape(kept)).Append('"');
        }

        var rel = relations.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(LinkRelations.Contains);
        if (opensTab)
        {
            rel = rel.Concat(["noopener", "noreferrer"]);
        }

        var allRelations = string.Join(' ', rel.Select(r => r.ToLowerInvariant()).Distinct());
        if (allRelations.Length > 0)
        {
            output.Append(" rel=\"").Append(allRelations).Append('"');
        }

        return output.ToString();
    }

    /// <summary>The value to write for an attribute, or null to leave it out</summary>
    private string? CleanAttribute(string element, string name, string value, bool inSvg)
    {
        if (name == "style")
        {
            var css = _css.CleanDeclarations(value);
            return css.Length > 0 ? css : null;
        }

        if (GlobalAttributes.Contains(name) || AriaAttribute().IsMatch(name))
        {
            return value;
        }

        if (inSvg)
        {
            if (SvgAddressAttributes.Contains(name))
            {
                return element == "a" ? Link(value, LinkSchemes)
                    : SvgImages.Contains(element) ? _files.Find(value)
                    : PartOfThePage(value);
            }

            return SvgAttributes.Contains(name) ? _css.CleanValue(value)
                : element == "a" && name == "target" && LinkTargets.Contains(value) ? value
                : null;
        }

        if (!ElementAttributes.TryGetValue(element, out var allowed) || !allowed.Contains(name))
        {
            return null;
        }

        return name switch
        {
            "href" => Link(value, LinkSchemes),
            "src" => FileAddress(value),
            "srcset" => SourceSet(value),
            "target" => LinkTargets.Contains(value) ? value : null,
            _ => value
        };
    }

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

    /// <summary>The candidates of a srcset that are files of the page</summary>
    private string? SourceSet(string value)
    {
        // As the HTML standard reads it: an address is all up to the next space, and may hold commas inside
        var kept = new List<string>();
        for (var at = 0; at < value.Length;)
        {
            while (at < value.Length && (char.IsWhiteSpace(value[at]) || value[at] == ','))
            {
                at++;
            }

            var start = at;
            while (at < value.Length && !char.IsWhiteSpace(value[at]))
            {
                at++;
            }

            var name = value[start..at];
            var size = "";
            if (!name.EndsWith(','))
            {
                var comma = value.IndexOf(',', at);
                var end = comma < 0 ? value.Length : comma;
                size = value[at..end].Trim();
                at = end;
            }

            name = name.TrimEnd(',');
            if (name.Length > 0 && FileAddress(name) is { } address)
            {
                kept.Add(SourceSize().IsMatch(size) ? $"{address} {size}" : address);
            }
        }

        return kept.Count > 0 ? string.Join(", ", kept) : null;
    }

    //
    // Text
    //

    private static string Value(HtmlNode node, string attribute) => Decode(node.GetAttributeValue(attribute, "") ?? "");

    // An entity this doesn't know stays as the text it is, & and all; what is written is what was checked
    private static string Decode(string value) => RemoveControls(WebUtility.HtmlDecode(value ?? ""));

    private static string Escape(string value) =>
        value.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>The text of an element that holds text only</summary>
    private static string TextOf(HtmlNode node)
    {
        var text = new StringBuilder();
        foreach (var child in node.ChildNodes.OfType<HtmlTextNode>())
        {
            AppendText(text, child.Text);
        }

        return text.ToString().Trim();
    }

    // The & stays: in text an entity is only ever a character, never the start of a tag
    private static void AppendText(StringBuilder output, string text) =>
        output.Append(RemoveControls(text).Replace("<", "&lt;").Replace(">", "&gt;"));

    private static string RemoveControls(string text) => Controls().Replace(text, "");

    //
    // What was left out
    //

    private void Dropped(string what)
    {
        what = RemoveControls(what).ReplaceLineEndings(" ");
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

    private static FrozenSet<string> Set(string names) =>
        names.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^aria-[a-z]+\z")]
    private static partial Regex AriaAttribute();

    [GeneratedRegex(@"^([a-zA-Z][a-zA-Z0-9+.\-]*):")]
    private static partial Regex Scheme();

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)?[wx]\z")]
    private static partial Regex SourceSize();

    [GeneratedRegex(@"[\x00-\x08\x0B\x0E-\x1F\x7F]")]
    private static partial Regex Controls();
}
