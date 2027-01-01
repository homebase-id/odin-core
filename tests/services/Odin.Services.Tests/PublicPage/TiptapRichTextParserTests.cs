using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using Odin.Services.PublicPage.Posts;

namespace Odin.Services.Tests.PublicPage;

public class TiptapRichTextParserTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "PublicPage", "Fixtures", name));

    private static string? Render(string json) => TiptapRichTextParser.Parse(JsonDocument.Parse(json).RootElement);

    private static string? Excerpt(string json, int maxLength) =>
        TiptapRichTextParser.Excerpt(JsonDocument.Parse(json).RootElement, maxLength);

    [Test]
    public void AllBlocks_RenderSemanticHtml()
    {
        var html = Render(Fixture("tiptap-all-blocks.json"))!;

        // one level down: the page's h1 is its title
        Assert.That(html, Does.Contain("<h2>Every block</h2>"));
        Assert.That(html, Does.Contain("<h4>A third-level heading</h4>"));
        Assert.That(html, Does.Not.Contain("<h1"));
        Assert.That(html, Does.Contain("<strong>bold</strong>"));
        Assert.That(html, Does.Contain("<u><em> italic</em></u>"));
        Assert.That(html, Does.Contain("<s> strike</s>"));
        Assert.That(html, Does.Contain("<kbd> Ctrl</kbd>"));
        Assert.That(html, Does.Contain("<sup>2</sup>"));
        Assert.That(html, Does.Contain("<sub>2</sub>"));
        Assert.That(html, Does.Contain("<a href=\"https://example.com\">a link</a>"));
        Assert.That(html, Does.Contain("<a href=\"https://frodo.dotyou.cloud\">@frodo.dotyou.cloud</a>"));
        Assert.That(html, Does.Contain("<sup>[1]</sup>"));
        Assert.That(html, Does.Contain("<code>E = mc^2</code>"));
        Assert.That(html, Does.Contain("<pre>\\int_0^1 x\\,dx</pre>"));
        Assert.That(html, Does.Contain("<blockquote><p>A quote</p>"));
        Assert.That(html, Does.Contain("<pre><code>const a = 1;\nconst b = 2;</code></pre>"));
        Assert.That(html, Does.Contain("<li><p>two</p>\n<ol><li>"));
        Assert.That(html, Does.Contain("<li><p>&#9745; done</p>"));
        Assert.That(html, Does.Contain("<li><p>&#9744; to do</p>"));
        Assert.That(html, Does.Contain("<th><p>Name</p>"));
        Assert.That(html, Does.Contain("<td><p>a</p>"));
        Assert.That(html, Does.Contain("<aside role=\"note\" aria-label=\"Warning\">"));
        Assert.That(html, Does.Contain("<details><summary>More</summary>"));
        Assert.That(html, Does.Contain("<figure><figcaption>Its caption</figcaption></figure>"));
        Assert.That(html, Does.Not.Contain("<img").And.Not.Contain("pst_rtei").And.Not.Contain("<figure></figure>"));
        Assert.That(html, Does.Contain("<a href=\"https://example.com/post\">Example post</a><p>A description</p>"));
        Assert.That(html, Does.Contain("<hr/>"));
        Assert.That(html, Does.Contain("<li value=\"1\"><p>The note</p>"));
        Assert.That(html, Does.Not.Contain("<p><figure"));
    }

    [Test]
    public void UnsafeContent_IsEncodedOrDropped()
    {
        var json = """
                   {"type":"doc","content":[
                     {"type":"paragraph","content":[
                       {"type":"text","text":"<script>alert(1)</script>"},
                       {"type":"text","text":"bad","marks":[{"type":"link","attrs":{"href":"javascript:alert(1)"}}]},
                       {"type":"text","text":"mail","marks":[{"type":"link","attrs":{"href":"mailto:a@b.co"}}]},
                       {"type":"text","text":"anchor","marks":[{"type":"link","attrs":{"href":"#notes"}}]},
                       {"type":"text","text":"path","marks":[{"type":"link","attrs":{"href":"/posts/blog/a?x=1"}}]},
                       {"type":"text","text":"rel","marks":[{"type":"link","attrs":{"href":"../a.html"}}]},
                       {"type":"text","text":"x1","marks":[{"type":"link","attrs":{"href":"//evil.test/a"}}]},
                       {"type":"text","text":"x2","marks":[{"type":"link","attrs":{"href":"/\\evil.test"}}]},
                       {"type":"text","text":"x3","marks":[{"type":"link","attrs":{"href":"data:text/html,<b>"}}]},
                       {"type":"text","text":"x4","marks":[{"type":"link","attrs":{"href":"vbscript:msgbox"}}]},
                       {"type":"text","text":"x5","marks":[{"type":"link","attrs":{"href":"file:///etc/passwd"}}]},
                       {"type":"text","text":"x6","marks":[{"type":"link","attrs":{"href":"java\tscript:alert(1)"}}]}]},
                     {"type":"mystery","content":[{"type":"paragraph","content":[{"type":"text","text":"kept"}]}]}]}
                   """;
        var html = Render(json)!;

        Assert.That(html, Does.Not.Contain("<script>"));
        Assert.That(html, Does.Contain("&lt;script&gt;"));
        Assert.That(html, Does.Not.Contain("javascript:"));
        Assert.That(html, Does.Contain("<a href=\"mailto:a@b.co\">mail</a>"));
        Assert.That(html, Does.Contain("anchorpathrelx1x2x3x4x5x6"));
        Assert.That(html, Does.Contain("<p>kept</p>"));
    }

    [Test]
    public void APicture_IsOnlyItsCaption_AndOneWithoutIsNothing()
    {
        string Doc(string attrs) => $$"""{"type":"doc","content":[{"type":"gallery","content":[{"type":"image","attrs":{{attrs}}}]}]}""";

        Assert.That(Render(Doc("""{"fileKey":"own","fileId":"f2","alt":"A cow","align":"left","width":320}""")),
            Is.EqualTo("<div><figure><figcaption>A cow</figcaption></figure>\n</div>\n"));
        foreach (var attrs in new[] { """{"fileKey":"own","caption":"","alt":"A cow"}""", """{"src":"https://x.test/a.jpg"}""", """{"src":"javascript:alert(1)","alt":"x"}""" })
        {
            Assert.That(Render(Doc(attrs)), Is.Empty, attrs);
        }
    }

    [Test]
    public void TaskItem_PutsTheBoxInsideItsFirstParagraph()
    {
        var json = """
                   {"type":"doc","content":[{"type":"taskList","content":[
                     {"type":"taskItem","attrs":{"checked":true},"content":[
                       {"type":"paragraph","content":[{"type":"text","text":"first"}]},
                       {"type":"paragraph","content":[{"type":"text","text":"second"}]}]},
                     {"type":"taskItem","attrs":{"checked":false},"content":[
                       {"type":"bulletList","content":[]}]},
                     {"type":"taskItem","attrs":{"checked":false}}]}]}
                   """;
        var html = Render(json)!;

        Assert.That(html, Does.Contain("<li><p>&#9745; first</p>\n<p>second</p>\n</li>"));
        Assert.That(html, Does.Contain("<li>&#9744; <ul></ul>\n</li>"));
        Assert.That(html, Does.Contain("<li>&#9744; </li>"));
    }

    [Test]
    public void Footnotes_WithoutAnId_HaveANumberEach()
    {
        var html = Render("""
            {"type":"doc","content":[{"type":"paragraph","content":[
              {"type":"footnoteReference","attrs":{"id":"1"}},{"type":"footnoteReference","attrs":{}},{"type":"footnoteReference"}]}]}
            """)!;
        Assert.That(html, Is.EqualTo("<p><sup>[1]</sup><sup>[2]</sup><sup>[3]</sup></p>\n"));
    }

    /// <summary>
    /// The text is in the same document as the browser app: an id, a class or a name would be taken for one of the app's own
    /// </summary>
    [TestCase("tiptap-all-blocks.json")]
    [TestCase("journal-article.json")]
    public void NoElement_HasAnIdAClassOrAName(string fixture)
    {
        AssertNothingToMistake(Render(Fixture(fixture))!);
    }

    [Test]
    public void AHeadingCalledRoot_IsNotTheAppsRoot()
    {
        foreach (var text in new[] { "Root", "Page text" })
        {
            var html = Render($$"""{"type":"doc","content":[{"type":"heading","attrs":{"level":1},"content":[{"type":"text","text":"{{text}}"}]}]}""")!;
            Assert.That(html, Is.EqualTo($"<h2>{text}</h2>\n"));
        }
    }

    internal static void AssertNothingToMistake(string html)
    {
        var attributes = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html).Body!.QuerySelectorAll("*")
            .SelectMany(element => element.Attributes.Select(attribute => attribute.Name)).Distinct();
        Assert.That(attributes, Is.SubsetOf(new[] { "href", "src", "alt", "datetime", "open", "value", "start", "colspan", "rowspan", "role", "aria-label" }));
    }

    [Test]
    public void LoneSurrogate_DropsOnlyThatString()
    {
        // what JSON.stringify writes for an emoji cut in half
        var json = """
                   {"type":"doc","content":[
                     {"type":"paragraph","content":[{"type":"text","text":"cut \ud83d"}]},
                     {"type":"paragraph","content":[{"type":"text","text":"kept"}]}]}
                   """;

        Assert.That(Render(json), Is.EqualTo("<p></p>\n<p>kept</p>\n"));
    }

    [Test]
    public void JournalArticle_RendersEveryNodeAndAttr()
    {
        var html = Render(Fixture("journal-article.json"))!;

        // alignment and indent are presentation, left to the JS viewer
        Assert.That(html, Does.Contain("<h2>Field notes</h2>"));
        Assert.That(html, Does.Contain("<h3>Indented heading</h3>"));
        Assert.That(html, Does.Contain("<p>Read "));
        Assert.That(html, Does.Not.Contain("style="));

        // a note link is its label, as text
        Assert.That(html, Does.Contain("Read My &lt;b&gt;other&lt;/b&gt; note and "));
        Assert.That(html, Does.Not.Contain("7f1c2e0a"));

        // marks
        Assert.That(html, Does.Contain("<a href=\"https://example.com/a?b=1&amp;c=&quot;2&quot;\">this</a>"));
        Assert.That(html, Does.Contain("<u>, not </u>"));
        Assert.That(html, Does.Contain("<s> or </s>"));
        Assert.That(html, Does.Contain("<code> or </code>"));
        Assert.That(html, Does.Contain("H<sub>2</sub>O and x<sup>2</sup>"));
        Assert.That(html, Does.Contain("<code>a&lt;b &amp;&amp; &quot;c&quot;</code>"));
        Assert.That(html, Does.Contain("<pre>\\frac{1}{2} &lt; x</pre>"));

        // nested task lists
        Assert.That(html, Does.Contain("<li><p>&#9745; outer done</p>\n<ul><li><p>&#9744; inner to do</p>"));

        // tables keep a real colspan and drop one that is not a number
        Assert.That(html, Does.Contain("<th colspan=\"2\"><p>Wide header</p>"));
        Assert.That(html, Does.Contain("<td><p>right</p>"));

        // images: the paragraph that holds them is a div; caption null shows the alt, "" shows none
        Assert.That(html, Does.Contain(
            "<div><figure><figcaption>Alt &quot;quoted&quot;</figcaption></figure>"));
        Assert.That(html, Does.Not.Contain("Hidden caption"));
        Assert.That(html, Does.Contain("<figcaption>&lt;script&gt;alert(1)&lt;/script&gt;</figcaption>"));
        Assert.That(html, Does.Not.Contain("bad src"));

        // galleries keep their captions; the layout is presentation, left to the JS viewer, and so are the pictures
        Assert.That(html, Does.Contain("<div><figure><figcaption>M1</figcaption></figure>"));
        Assert.That(html, Does.Not.Contain("<img").And.Not.Contain("pst_rtei").And.Not.Contain("<figure></figure>"));
        Assert.That(html, Does.Not.Contain("gallery-"));

        // link previews
        Assert.That(html, Does.Contain(
            "<div><a href=\"https://journal.example/post\">A &quot;great&quot; &lt;post&gt;</a><p>&lt;img src=x onerror=alert(1)&gt;</p></div>"));
        Assert.That(html, Does.Contain("<a href=\"https://no-title.example/path\">no-title.example</a></div>"));
        Assert.That(html, Does.Not.Contain("Bad preview"));

        // toggles, callouts
        Assert.That(html, Does.Contain("<details><summary>Details</summary><p>toggle body</p>"));
        Assert.That(html, Does.Contain("<summary>&lt;/summary&gt;&lt;script&gt;alert(1)&lt;/script&gt;</summary>"));
        Assert.That(html, Does.Contain("<aside role=\"note\" aria-label=\"Tip\"><p>A tip</p>"));
        Assert.That(html, Does.Contain("<aside role=\"note\" aria-label=\"Error\">"));
        Assert.That(html, Does.Contain("<aside role=\"note\" aria-label=\"Info\"><p>Bad variant</p>"));

        Assert.That(html, Does.Contain("<sup>[1]</sup>"));
        Assert.That(html, Does.Contain("<li value=\"1\"><p>The footnote</p>\n</li>"));

        // nodes this renderer does not know keep their text
        Assert.That(html, Does.Contain("<p>future text kept</p>"));
        Assert.That(html, Does.Contain("loose &lt;text&gt;"));
    }

    [Test]
    public void JournalArticle_LeavesItsLiveBlocksOut()
    {
        var html = Render(Fixture("journal-article.json"))!;

        // the page draws them, and nothing says so here
        Assert.That(html, Does.Not.Contain("open the page"));
        Assert.That(html, Does.Not.Contain("pwned"));
        Assert.That(html, Does.Not.Contain("export default"));
        Assert.That(html, Does.Not.Contain("graph TD"));
        Assert.That(html, Does.Not.Contain("alert(2)").And.Not.Contain("base64"));
        // the rest of the info string is not the language
        Assert.That(html, Does.Not.Contain("k3f9"));
        Assert.That(html, Does.Not.Contain("wide"));
        Assert.That(html, Does.Contain("<pre><code>evil language</code></pre>"));
        Assert.That(html, Does.Contain("<pre><code>plain code</code></pre>"));
    }

    private static string CodeBlock(string? language, string source) =>
        new JsonObject
        {
            ["type"] = "doc",
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "codeBlock",
                ["attrs"] = new JsonObject { ["language"] = language },
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = source })
            })
        }.ToJsonString();

    private const string CommentedSource = "// don't reword\n/* secret note */\n<!-- hidden -->\nconst x = 1;";

    [TestCase("react")]
    [TestCase("react id=k3f9")]
    [TestCase("react wide id=k3f9")]
    [TestCase("  React   wide ")]
    [TestCase("html")]
    [TestCase("html id=k3f9 wide")]
    [TestCase("HTML")]
    [TestCase("html!")]
    [TestCase("\"react\" wide")]
    [TestCase("mermaid")]
    [TestCase("mermaid id=k3f9")]
    [TestCase("Mermaid wide")]
    [TestCase("svg")]
    [TestCase("svg id=k3f9")]
    [TestCase("SVG wide id=k3f9")]
    public void ALiveBlock_IsLeftOut(string language)
    {
        Assert.That(Render(CodeBlock(language, CommentedSource)), Is.Empty);
    }

    [TestCase("ts", "<pre><code>// keep &lt;b&gt;</code></pre>\n")]
    [TestCase("sh id=k3f9", "<pre><code>// keep &lt;b&gt;</code></pre>\n")]
    [TestCase("reactive", "<pre><code>// keep &lt;b&gt;</code></pre>\n")]
    [TestCase(null, "<pre><code>// keep &lt;b&gt;</code></pre>\n")]
    public void OrdinaryCodeBlock_IsEscapedSource(string? language, string expected)
    {
        Assert.That(Render(CodeBlock(language, "// keep <b>")), Is.EqualTo(expected));
    }

    [Test]
    public void JournalArticle_EmitsNoScriptOrUnsafeMarkup()
    {
        var html = Render(Fixture("journal-article.json"))!;

        Assert.That(html, Does.Not.Contain("<script"));
        Assert.That(html, Does.Not.Contain("<svg"));
        Assert.That(html, Does.Not.Contain("<b>"));
        Assert.That(html, Does.Not.Contain("<img src=x"));
        Assert.That(html, Does.Not.Contain("javascript:").IgnoreCase);
        Assert.That(html, Does.Not.Contain("data:text"));
        // no event handler attribute of any name
        Assert.That(html, Does.Not.Match(@"<[^>]*\son\w+\s*="));
        // the unsafe links keep their text
        Assert.That(html, Does.Contain("</u>that<s>"));
        Assert.That(html, Does.Contain("</code>data. H"));
    }

    [TestCase("""{"type":"doc","content":[{"type":"text","text":"a"},{"type":"text","text":"b"}],"content":[]}""")]
    [TestCase("""{"type":"doc","content":[{"type":"paragraph","attrs":{"indent":"x","textAlign":5},"content":"no"}]}""")]
    [TestCase("""{"type":"doc","content":[{"type":"codeBlock","attrs":{"language":["html"]},"content":[{"type":"text","text":"<b>"}]}]}""")]
    [TestCase("""{"type":"doc","content":[{"type":"noteLink","attrs":{"label":7}},{"type":"image","attrs":{"width":"1e400"}}]}""")]
    [TestCase("""[]""")]
    public void OddDocuments_NeverThrow(string json)
    {
        Assert.DoesNotThrow(() => Render(json));
        Assert.DoesNotThrow(() => Excerpt(json, 160));
    }

    [Test]
    public void Excerpt_IsProseOnly()
    {
        var excerpt = Excerpt(Fixture("journal-article.json"), 1000)!;

        Assert.That(excerpt, Does.StartWith("Field notes Indented heading Read My <b>other</b> note and this, not that"));
        Assert.That(excerpt, Does.Contain("outer done inner to do"));
        Assert.That(excerpt, Does.Contain("inner to do Wide header left right toggle body"));
        Assert.That(excerpt, Does.Contain("A tip"));
        Assert.That(excerpt, Does.Contain("future text kept"));
        // no code (live blocks or not), math, captions, previews or footnotes
        Assert.That(excerpt, Does.Not.Contain("pwned"));
        Assert.That(excerpt, Does.Not.Contain("graph TD"));
        Assert.That(excerpt, Does.Not.Contain("plain code"));
        Assert.That(excerpt, Does.Not.Contain("frac"));
        Assert.That(excerpt, Does.Not.Contain("a<b"));
        Assert.That(excerpt, Does.Not.Contain("Alt"));
        Assert.That(excerpt, Does.Not.Contain("great"));
        Assert.That(excerpt, Does.Not.Contain("The footnote"));
        Assert.That(excerpt, Does.Not.Contain("  "));
    }

    [Test]
    public void Excerpt_CutsAtAWordWithAnEllipsis()
    {
        var excerpt = Excerpt(Fixture("journal-article.json"), 40)!;
        Assert.That(excerpt.Length, Is.LessThanOrEqualTo(40));
        Assert.That(excerpt, Is.EqualTo("Field notes Indented heading Read My…"));
    }

    [Test]
    public void Excerpt_OfALiveBlockOnlyDocument_IsNull()
    {
        var json = """{"type":"doc","content":[{"type":"codeBlock","attrs":{"language":"html id=abcd"},"content":[{"type":"text","text":"<p>lots of html</p>"}]}]}""";
        Assert.That(Excerpt(json, 160), Is.Null);
    }

    [Test]
    public void Footnotes_AreNumberedByReferenceOrder_WhereverTheSectionIs()
    {
        var html = Render("""
            {"type":"doc","content":[
              {"type":"footnotes","content":[
                {"type":"footnote","attrs":{"id":"b"},"content":[{"type":"paragraph","content":[{"type":"text","text":"B"}]}]},
                {"type":"footnote","attrs":{"id":"a"},"content":[{"type":"paragraph","content":[{"type":"text","text":"A"}]}]}]},
              {"type":"paragraph","content":[{"type":"text","text":"x"},{"type":"footnoteReference","attrs":{"id":"a"}},
                {"type":"footnoteReference","attrs":{"id":"b"}}]}]}
            """)!;
        Assert.That(html, Does.Contain("<li value=\"2\"><p>B</p>"));
        Assert.That(html, Does.Contain("<li value=\"1\"><p>A</p>"));
    }

    [Test]
    public void NoteLink_KeepsItsMarks()
    {
        var html = Render("""
            {"type":"doc","content":[{"type":"paragraph","content":[
              {"type":"noteLink","attrs":{"noteId":"n","label":"Other <note>"},"marks":[{"type":"bold"}]}]}]}
            """)!;
        Assert.That(html, Does.Contain("<strong>Other &lt;note&gt;</strong>"));
    }

    [Test]
    public void Excerpt_PutsNoSpaceBeforeInlineAtoms_AndCollapsesWhitespaceAsItGoes()
    {
        var excerpt = Excerpt("""
            {"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"Water boils"},
              {"type":"footnoteReference","attrs":{"id":"a"}},{"type":"text","text":", usually"}]}]}
            """, 160);
        Assert.That(excerpt, Is.EqualTo("Water boils, usually"));

        var spaced = "{\"type\":\"doc\",\"content\":[{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"" +
                     new string(' ', 500) + "prose\"}]}]}";
        Assert.That(Excerpt(spaced, 160), Is.EqualTo("prose"));
    }
}
