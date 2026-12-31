using System;
using System.IO;
using System.Text.Json.Nodes;
using NUnit.Framework;
using Odin.Services.PublicPage.Posts;

namespace Odin.Services.Tests.PublicPage;

public class PlateRichTextParserTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "PublicPage", "Fixtures", name));

    private static string? Render(string json, PayloadUrlResolver? url = null) =>
        PlateRichTextParser.Parse(JsonNode.Parse(json), url);

    private static string? Url(string key, string? fileId) =>
        fileId == null ? $"https://x.test/payload?key={key}" : $"https://x.test/payload?fileId={fileId}&key={key}";

    [Test]
    public void EditorArticle_RendersAllKnownNodes()
    {
        var html = Render(Fixture("editor-article.json"), Url)!;

        // one level down: the page's h1 is its title
        Assert.That(html, Does.Contain("<h2>Trip notes</h2>"));
        Assert.That(html, Does.Contain("<h3>Packing</h3>"));
        Assert.That(html, Does.Not.Contain("<h1>"));
        Assert.That(html, Does.Contain("<strong>early</strong>"));
        Assert.That(html, Does.Contain("<em><strong>late</strong></em>"));
        Assert.That(html, Does.Contain("<u>zoom</u>"));
        Assert.That(html, Does.Contain("<s>pan</s>"));
        Assert.That(html, Does.Contain("<kbd>Ctrl</kbd>"));
        Assert.That(html, Does.Contain("<code>map.zoom()</code>"));
        Assert.That(html, Does.Contain("<a href=\"https://frodo.dotyou.cloud\">@frodo.dotyou.cloud</a>"));
        Assert.That(html, Does.Contain("<a href=\"https://example.com/map\">the route</a>"));
        Assert.That(html, Does.Contain("<ul>"));
        Assert.That(html, Does.Contain("<ol><li>Bread</li>"));
        Assert.That(html, Does.Contain("<li>Boots</li>"));
        Assert.That(html, Does.Contain("<blockquote>Not all those who wander are lost.</blockquote>"));
        Assert.That(html, Does.Contain("<pre><code>const pack = [&#39;boots&#39;];\n\npack.push(&#39;food&#39;);</code></pre>"));
        Assert.That(html, Does.Contain("<img src=\"https://x.test/payload?key=pst_rtei0\""));
        Assert.That(html, Does.Contain("<p>The end.</p>"));
        Assert.That(html, Does.Contain("Second line."));
    }

    [Test]
    public void ImporterArticle_DoesNotThrowAndKeepsText()
    {
        var html = Render(Fixture("importer-article.json"), Url)!;

        Assert.That(html, Does.Contain("<a href=\"https://blog.example.com/post\">https://blog.example.com/post</a>"));
        Assert.That(html, Does.Contain("<a href=\"https://sam.dotyou.cloud\">@sam.dotyou.cloud</a>"));
        Assert.That(html, Does.Contain("<strong>bold</strong>"));
        Assert.That(html, Does.Contain("<em><strong>bold italic</strong></em>"));
        Assert.That(html, Does.Contain("<h4>A third-level heading</h4>"));
        Assert.That(html, Does.Contain("<figcaption>A caption</figcaption>"));
        Assert.That(html, Does.Contain("<img src=\"https://blog.example.com/remote.jpg\" alt=\"\" />"));
        Assert.That(html, Does.Contain("Inside a div"));
        Assert.That(html, Does.Contain("<blockquote><p>Quoted paragraph</p>"));
        Assert.That(html, Does.Contain("<a href=\"https://blog.example.com/post\">Read the original</a>"));
        Assert.That(html, Does.Contain("unknown tag text"));
    }

    [Test]
    public void LocalImage_WithoutPayloadUrl_RendersNothing()
    {
        var html = Render("""[{"type":"local_image","fileKey":"k","children":[{"text":""}]}]""");
        Assert.That(html, Is.EqualTo(""));
    }

    [Test]
    public void LocalImage_WithFileId_PassesItToThePayloadUrl()
    {
        var html = Render(
            """[{"type":"local_image","fileKey":"k","fileId":"f1","children":[{"text":""}]}]""", Url);
        Assert.That(html, Is.EqualTo("<img src=\"https://x.test/payload?fileId=f1&amp;key=k\" alt=\"\" />\n"));
    }

    [Test]
    public void ObjectBody_DoesNotThrow()
    {
        Assert.DoesNotThrow(() => Render("""{"type":"p","children":[{"text":"hi"}]}"""));
        Assert.That(Render("""{"foo":1}"""), Is.EqualTo(""));
        Assert.That(Render("""[null, 5, "s", {"type":5}]"""), Is.EqualTo(""));
        Assert.That(PlateRichTextParser.Parse(null), Is.Null);
    }

    [Test]
    public void LoneSurrogate_DropsOnlyThatString_AndDuplicateKeysNeverThrow()
    {
        Assert.That(Render("""[{"type":"p","children":[{"text":"cut \ud83d"}]},{"type":"p","children":[{"text":"kept"}]}]"""),
            Is.EqualTo("<p></p>\n<p>kept</p>\n"));
        Assert.That(Render("""[{"type":"p","type":"h1","children":[{"text":"x"}]}]"""), Is.Null);
    }

    [Test]
    public void UnknownNode_RendersChildren()
    {
        var html = Render("""[{"type":"mystery","children":[{"text":"inner","bold":true}]}]""");
        Assert.That(html, Is.EqualTo("<strong>inner</strong>"));
    }

    [Test]
    public void TextIsEncodedAndHrefsRestricted()
    {
        var html = Render("""
            [{"type":"p","children":[
              {"text":"<script>alert(1)</script>"},
              {"type":"a","url":"javascript:alert(1)","children":[{"text":"bad"}]},
              {"type":"a","url":"mailto:a@b.co","children":[{"text":"mail"}]},
              {"type":"a","url":"https://a.test/?q=\"x\"","children":[{"text":"ok"}]},
              {"type":"mention","value":"x\"><script>","children":[{"text":""}]}
            ]}]
            """)!;

        Assert.That(html, Does.Not.Contain("<script>"));
        Assert.That(html, Does.Not.Contain("javascript:"));
        Assert.That(html, Does.Contain("&lt;script&gt;"));
        Assert.That(html, Does.Contain("<a href=\"mailto:a@b.co\">mail</a>"));
        Assert.That(html, Does.Contain("href=\"https://a.test/?q=&quot;x&quot;\""));
        Assert.That(html, Does.Contain("bad"));
    }

    private static string CodeBlock(string? lang, params string[] lines) =>
        new JsonArray(new JsonObject
        {
            ["type"] = "code_block",
            ["lang"] = lang,
            ["children"] = new JsonArray(Array.ConvertAll(lines, line => (JsonNode)new JsonObject
            {
                ["type"] = "code_line", ["children"] = new JsonArray(new JsonObject { ["text"] = line })
            }))
        }).ToJsonString();

    [TestCase("react", "<p><em>Interactive block: open the page to view it.</em></p>\n")]
    [TestCase("html id=k3f9", "<p><em>Interactive block: open the page to view it.</em></p>\n")]
    [TestCase("mermaid", "<p><em>Diagram: open the page to view it.</em></p>\n")]
    public void LiveCodeBlock_RendersPlaceholderOnly(string lang, string expected)
    {
        Assert.That(Render(CodeBlock(lang, "// don't reword", "/* secret */ <script>x</script>")), Is.EqualTo(expected));
    }

    [Test]
    public void SvgCodeBlock_RendersAsDataUriImage()
    {
        var html = Render(CodeBlock("svg", "<svg onload=\"alert(1)\">", "<!-- don't reword --></svg>"));
        var src = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("<svg onload=\"alert(1)\">\n<!-- don't reword --></svg>"));

        Assert.That(html, Is.EqualTo($"<figure><img alt=\"Drawing\" src=\"data:image/svg+xml;base64,{src}\" /></figure>\n"));
    }

    [TestCase("javascript")]
    [TestCase(null)]
    public void OrdinaryCodeBlock_IsEscapedSource(string? lang)
    {
        Assert.That(Render(CodeBlock(lang, "// keep", "<b>")), Is.EqualTo("<pre><code>// keep\n&lt;b&gt;</code></pre>\n"));
    }

    [TestCase("""[{"type":"p","children":[{"text":"Born in "},{"text":"Bag End","bold":true}]},{"type":"p","children":[{"text":""}]}]""", "Born in Bag End")]
    [TestCase("""[{"type":"p","children":[{"text":"One"}]},{"type":"ul","children":[{"type":"li","children":[{"type":"lic","children":[{"text":"Two"}]}]},{"type":"li","children":[{"type":"lic","children":[{"text":"Three"}]}]}]}]""", "One Two Three")]
    [TestCase("""[{"type":"p","children":[{"text":"See "},{"type":"a","url":"https://a.test","children":[{"text":"this"}]},{"text":" by "},{"type":"mention","value":"sam.test","children":[{"text":""}]},{"text":""}]}]""", "See this by @sam.test")]
    [TestCase("[]", "")]
    [TestCase("""[{"type":"p","children":[{"text":" "}]}]""", "")]
    [TestCase("""[{"type":"p","children":[{"text":"By"},{"type":"mention","children":[{"text":""}]}]}]""", "By")]
    [TestCase("""[{"type":"p","\ud800":1,"children":[{"text":"unreadable"}]}]""", "")]
    [TestCase("""[{"type":"p","type":"p","children":[{"text":"unreadable"}]}]""", "")]
    public void ToPlainText_RichText_LosesItsMarkup(string stored, string expected)
    {
        Assert.That(PlateRichTextParser.ToPlainText(stored), Is.EqualTo(expected));
    }

    [TestCase("A hobbit of the Shire.")]
    [TestCase("[sic] A hobbit")]
    [TestCase("[1, 2]")]
    [TestCase("42")]
    [TestCase("")]
    [TestCase(null)]
    public void ToPlainText_PlainText_StaysAsItIs(string? stored)
    {
        Assert.That(PlateRichTextParser.ToPlainText(stored), Is.EqualTo(stored));
    }
}
