#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Odin.Services.PublicPage.Seo;
using static Odin.Services.PublicPage.Posts.HtmlSafe;

namespace Odin.Services.PublicPage.Posts;

/// <summary>
/// Renders a Tiptap JSON document (the shared rich-text schema) to semantic HTML for server-side rendered pages.
/// Never throws: unknown nodes render their children, and a document it can't read renders as null.
/// Math is emitted as plain text (no KaTeX here). No element has an id or a class: this is in the same document as the
/// browser app, which would take an author's heading "Root" for the element it draws in, or style it as one of its own.
/// </summary>
public static class TiptapRichTextParser
{
    /// <summary>Nodes that are their children in one tag; block tags end the line</summary>
    private static readonly Dictionary<string, (string Tag, bool Block)> SimpleTags = new()
    {
        ["blockquote"] = ("blockquote", true), ["bulletList"] = ("ul", true), ["listItem"] = ("li", true),
        ["tableRow"] = ("tr", true)
    };

    private static readonly Dictionary<string, string> CalloutLabels = new()
    {
        ["info"] = "Info", ["warning"] = "Warning", ["tip"] = "Tip", ["error"] = "Error"
    };

    /// <param name="doc">The Tiptap doc</param>
    /// <returns>The HTML, or null when the JSON is not a document this can read</returns>
    public static string? Parse(JsonElement doc) =>
        Guard(() => new Renderer().Render(JsonObject.Create(doc)));

    /// <summary>
    /// The document's prose as one line of plain text, cut at a word boundary to at most maxLength characters
    /// (with an ellipsis when cut), for a meta description, JSON-LD or RSS. Code blocks (live blocks included)
    /// and footnotes are left out. Null when there is no text or the document can't be read.
    /// </summary>
    public static string? Excerpt(JsonElement doc, int maxLength) =>
        Guard(() => JsonObject.Create(doc) is { } root ? ExcerptOf(root, maxLength) : null);

    /// <summary>Null for a document this can't read: not an object, or a node with duplicate keys
    /// (JsonObject only finds out when it is read)</summary>
    private static string? Guard(Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    private static string? ExcerptOf(JsonObject root, int maxLength)
    {
        var sb = new StringBuilder();
        ExcerptText(root, sb, maxLength * 2);
        var text = sb.ToString().Trim();
        return text.Length == 0 ? null : PageSeo.Cut(text, maxLength);
    }

    /// <summary>Appends text with every run of whitespace as one space, so the budget counts what is kept</summary>
    private static void Add(StringBuilder sb, string? text)
    {
        foreach (var c in text ?? "")
        {
            if (!char.IsWhiteSpace(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        }
    }

    private static void ExcerptText(JsonNode? node, StringBuilder sb, int enough)
    {
        if (node is not JsonObject obj || sb.Length >= enough) return;
        var attrs = obj["attrs"] as JsonObject;
        switch (Str(obj["type"]))
        {
            // the rest without prose keep their data in attrs, which this never reads
            case "codeBlock" or "footnotes":
                return;
            case "hardBreak":
                Add(sb, " ");
                return;
            case "noteLink":
                Add(sb, Str(attrs?["label"]));
                return;
            case "mention":
                if (Str(attrs?["id"])?.Trim() is { Length: > 0 } id) Add(sb, "@" + id);
                return;
            case "toggle":
                Add(sb, $" {Str(attrs?["summary"])} ");
                break;
        }

        Add(sb, Str(obj["text"]));
        if (obj["content"] is not JsonArray children) return;
        foreach (var child in children)
        {
            ExcerptText(child, sb, enough);
            // blocks are separate words; inline nodes run on
            if (child is JsonObject co && !IsInline(Str(co["type"]))) Add(sb, " ");
        }
    }

    private static bool IsInline(string? type) =>
        type is "text" or "noteLink" or "mention" or "footnoteReference" or "inlineMath" or "image" or "hardBreak";

    private sealed class Renderer
    {
        private readonly Dictionary<string, int> _footnoteNumbers = [];
        private readonly Dictionary<JsonObject, string> _unnamedFootnotes = new(ReferenceEqualityComparer.Instance);

        public string Render(JsonNode? node) => node is JsonObject obj ? RenderNode(obj) : "";

        private string Kids(JsonObject obj)
        {
            if (obj["content"] is not JsonArray children) return "";
            var sb = new StringBuilder();
            foreach (var child in children) sb.Append(Render(child));
            return sb.ToString();
        }

        private string RenderNode(JsonObject obj)
        {
            var attrs = obj["attrs"] as JsonObject;
            var type = Str(obj["type"]);
            if (type != null && SimpleTags.TryGetValue(type, out var simple))
            {
                return $"<{simple.Tag}>{Kids(obj)}</{simple.Tag}>{(simple.Block ? "\n" : "")}";
            }

            switch (type)
            {
                case "doc":
                    NumberFootnotes(obj);
                    return Kids(obj);
                case "text":
                    return RenderText(obj);
                case "paragraph":
                    // Journal's images are inline; a <figure> cannot live inside <p>
                    return HasImage(obj) ? $"<div>{Kids(obj)}</div>\n" : $"<p>{Kids(obj)}</p>\n";
                case "heading":
                {
                    // one level down: the page's h1 is its title
                    var level = Math.Clamp((Int(attrs?["level"]) ?? 1) + 1, 2, 6);
                    return $"<h{level}>{Kids(obj)}</h{level}>\n";
                }
                case "codeBlock":
                    return RenderCodeBlock(obj, attrs);
                case "orderedList":
                {
                    var start = Int(attrs?["start"]);
                    var startAttr = start is null or 1 ? "" : $" start=\"{start}\"";
                    return $"<ol{startAttr}>{Kids(obj)}</ol>\n";
                }
                case "taskList":
                    return $"<ul>{Kids(obj)}</ul>\n";
                case "taskItem":
                {
                    var box = Bool(attrs?["checked"]) ? "&#9745; " : "&#9744; ";
                    return $"<li>{TaskItemContent(obj, box)}</li>\n";
                }
                case "table":
                    return $"<table><tbody>{Kids(obj)}</tbody></table>\n";
                case "tableHeader":
                    return $"<th{Span(attrs)}>{Kids(obj)}</th>";
                case "tableCell":
                    return $"<td{Span(attrs)}>{Kids(obj)}</td>";
                case "horizontalRule":
                    return "<hr/>\n";
                case "hardBreak":
                    return "<br/>";
                case "image":
                    return RenderImage(attrs);
                case "gallery":
                    return Kids(obj) is { Length: > 0 } captions ? $"<div>{captions}</div>\n" : "";
                case "callout":
                {
                    var variant = Str(attrs?["variant"]) is { } v && CalloutLabels.ContainsKey(v) ? v : "info";
                    return $"<aside role=\"note\" aria-label=\"{CalloutLabels[variant]}\">{Kids(obj)}</aside>\n";
                }
                case "toggle":
                {
                    var summary = Str(attrs?["summary"])?.Trim();
                    return $"<details><summary>{Enc(string.IsNullOrEmpty(summary) ? "Details" : summary)}</summary>{Kids(obj)}</details>\n";
                }
                case "linkPreview":
                    return RenderLinkPreview(attrs);
                case "footnoteReference":
                    return $"<sup>[{FootnoteNumber(FootnoteId(obj))}]</sup>";
                case "footnotes":
                    return $"<hr/>\n<ol>{Kids(obj)}</ol>\n";
                case "footnote":
                {
                    var value = _footnoteNumbers.TryGetValue(FootnoteId(obj), out var n) ? $" value=\"{n}\"" : "";
                    return $"<li{value}>{Kids(obj)}</li>\n";
                }
                case "inlineMath":
                    return $"<code>{Enc(Str(attrs?["latex"]))}</code>";
                case "blockMath":
                    return $"<pre>{Enc(Str(attrs?["latex"]))}</pre>\n";
                case "mention":
                    return Mention(Str(attrs?["id"]));
                case "noteLink":
                    // a link to one of the author's private notes: only its label means anything to a reader.
                    // Its marks stay, as in the JS viewer
                    return RenderText(new JsonObject
                    {
                        ["text"] = Str(attrs?["label"]) ?? "", ["marks"] = obj["marks"]?.DeepClone()
                    });
                default:
                    // a node this renderer does not know: keep its text
                    return Str(obj["text"]) is { } text ? Enc(text) : Kids(obj);
            }
        }

        /// <summary>
        /// The language attr is the fence's whole info string ("html id=k3f9 wide"): its first word is the language.
        /// A live block (html, react, mermaid, svg) is left out.
        /// </summary>
        private static string RenderCodeBlock(JsonObject obj, JsonObject? attrs)
        {
            return IsLiveBlock(CodeLanguage(Str(attrs?["language"]))) ? "" : $"<pre><code>{Enc(PlainText(obj, "content"))}</code></pre>\n";
        }

        private static string RenderLinkPreview(JsonObject? attrs)
        {
            var href = SafeUrl(Str(attrs?["url"]));
            if (href == null) return "";
            var title = Str(attrs?["title"]);
            var label = string.IsNullOrWhiteSpace(title) ? Host(href) : title;
            var desc = Str(attrs?["description"]);
            var descHtml = string.IsNullOrWhiteSpace(desc) ? "" : $"<p>{Enc(desc)}</p>";
            return $"<div><a href=\"{Enc(href)}\">{Enc(label)}</a>{descHtml}</div>\n";
        }

        private string RenderText(JsonObject node)
        {
            var html = Enc(Str(node["text"])).Replace("\n", "<br/>");
            if (node["marks"] is not JsonArray marks) return html;

            var types = new Dictionary<string, JsonObject>();
            foreach (var m in marks)
            {
                if (m is JsonObject mo && Str(mo["type"]) is { } t) types[t] = mo;
            }

            html = WrapMarks(html, types.ContainsKey);
            if (types.TryGetValue("link", out var link))
            {
                // as the JS viewer, which doesn't follow an address without a scheme either
                var href = SafeUrl(Str((link["attrs"] as JsonObject)?["href"]), allowMailto: true);
                if (href != null) html = $"<a href=\"{Enc(href)}\">{html}</a>";
            }

            return html;
        }

        /// <summary>The checkbox goes inside the item's first paragraph, so it sits on the same line as the text</summary>
        private string TaskItemContent(JsonObject item, string box)
        {
            if (item["content"] is not JsonArray children || children.Count == 0) return box;

            var sb = new StringBuilder();
            var first = children[0] as JsonObject;
            if (first != null && Str(first["type"]) == "paragraph" && !HasImage(first))
            {
                sb.Append($"<p>{box}{Kids(first)}</p>\n");
            }
            else
            {
                sb.Append(box);
                sb.Append(Render(children[0]));
            }

            for (var i = 1; i < children.Count; i++) sb.Append(Render(children[i]));
            return sb.ToString();
        }

        /// <summary>What is written with a picture; the picture itself is the browser's</summary>
        private static string RenderImage(JsonObject? attrs)
        {
            // a picture the browser can't show either
            if (Str(attrs?["fileKey"]) == null && SafeUrl(Str(attrs?["src"])) == null) return "";

            // Journal: a null caption shows the alt text, "" shows none, anything else replaces the alt text
            var caption = attrs?["caption"] is null ? Str(attrs?["alt"]) : Str(attrs["caption"]);
            return string.IsNullOrWhiteSpace(caption) ? "" : $"<figure><figcaption>{Enc(caption)}</figcaption></figure>\n";
        }

        /// <summary>The footnote's id, or one of its own for a footnote without</summary>
        private string FootnoteId(JsonObject node)
        {
            if (Str((node["attrs"] as JsonObject)?["id"]) is { Length: > 0 } id) return id;
            if (!_unnamedFootnotes.TryGetValue(node, out var own))
            {
                own = $"\0{_unnamedFootnotes.Count + 1}";
                _unnamedFootnotes[node] = own;
            }

            return own;
        }

        /// <summary>As the JS viewer: references numbered in document order before anything renders, so a
        /// footnotes section anywhere gets the same numbers</summary>
        private void NumberFootnotes(JsonNode? node)
        {
            if (node is not JsonObject obj) return;
            if (Str(obj["type"]) == "footnoteReference")
            {
                FootnoteNumber(FootnoteId(obj));
                return;
            }

            if (obj["content"] is JsonArray children)
            {
                foreach (var child in children) NumberFootnotes(child);
            }
        }

        private int FootnoteNumber(string id)
        {
            if (!_footnoteNumbers.TryGetValue(id, out var n))
            {
                n = _footnoteNumbers.Count + 1;
                _footnoteNumbers[id] = n;
            }

            return n;
        }
    }

    private static bool HasImage(JsonObject obj)
    {
        if (obj["content"] is not JsonArray children) return false;
        foreach (var c in children)
        {
            if (c is JsonObject co && Str(co["type"]) == "image") return true;
        }

        return false;
    }

    private static string Span(JsonObject? attrs)
    {
        if (attrs == null) return "";
        var colspan = Int(attrs["colspan"]);
        var rowspan = Int(attrs["rowspan"]);
        return (colspan is > 1 and <= 1000 ? $" colspan=\"{colspan}\"" : "") +
               (rowspan is > 1 and <= 1000 ? $" rowspan=\"{rowspan}\"" : "");
    }

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;

    private static int? Int(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<double>(out var d) && !double.IsNaN(d) && Math.Abs(d) < int.MaxValue
            ? (int)d
            : null;
}
