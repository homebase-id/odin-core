#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Odin.Core.Serialization;
using Odin.Core.Time;
using Odin.Services.Drives;
using Odin.Services.PublicPage;
using Odin.Services.PublicPage.Posts;
using Odin.Services.PublicPage.Sites;

namespace Odin.Services.Tests.PublicPage;

/// <summary>The text the server sends of the homepage and the pages beside it (#2440)</summary>
public class PageTextTests
{
    private const string Fixture = "page-texts.json";

    /// <summary>
    /// The same file is in odin-js (public-app src/app/__fixtures__), where a test draws each page from the same data and
    /// looks for every text and link of it. So a text that changes here has to be there on the page too: copy the file
    /// this leaves over the one in both repos, and run both tests.
    /// </summary>
    [Test]
    public void EveryPage_HasTheTextItsSharedFixtureSays()
    {
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "PublicPage", "Fixtures", Fixture)))!;
        var expected = fixture.DeepClone();
        foreach (var page in fixture["pages"]!.AsArray())
        {
            var html = TextOf(fixture, page!).ReplaceLineEndings("\n");
            TiptapRichTextParserTests.AssertNothingToMistake(html);
            page!["text"] = new JsonArray(html.TrimEnd().Split('\n').Select(line => (JsonNode)line).ToArray());
            if (FirstPostsOf(fixture, page) is { } first) page["first"] = first;
        }

        var actual = Path.Combine(TestContext.CurrentContext.WorkDirectory, Fixture);
        File.WriteAllText(actual, fixture.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }) + "\n");
        foreach (var (was, now) in expected["pages"]!.AsArray().Zip(fixture["pages"]!.AsArray()))
        {
            Assert.That(now!["text"]!.ToJsonString(), Is.EqualTo(was!["text"]?.ToJsonString()), $"{now["name"]}: the new texts are in {actual}");
            Assert.That(now["first"]?.ToJsonString(), Is.EqualTo(was["first"]?.ToJsonString()), $"{now["name"]}: the new ones are in {actual}");
        }
    }

    private static string TextOf(JsonNode fixture, JsonNode page)
    {
        if (page["path"]!.GetValue<string>().Split('/') is ["", "posts", var slug, .. var post]) return PostTextOf(fixture, page, slug, post);

        return Write(SettingsOf(fixture, page), page["path"]!.GetValue<string>(), new PageData
        {
            Identity = fixture["identity"]!.GetValue<string>(),
            Profile = ProfileOf(fixture["siteData"]!.AsObject()),
            Posts = new PagePosts(ChannelsOf(fixture)),
            Connections = fixture["connections"]!.AsArray().Select(c => c!.GetValue<string>()).ToList(),
            Following = fixture["following"]!.AsArray().Select(c => c!.GetValue<string>()).ToList()
        }) ?? "";
    }

    private static string SettingsOf(JsonNode fixture, JsonNode page) => (page["template"] is { } template
        ? new JsonObject { ["themeId"] = "222", ["site"] = (fixture["templates"]![template.GetValue<string>()] ?? fixture["sites"]![template.GetValue<string>()])!.DeepClone() }
        : page["settings"]!).ToJsonString();

    private static List<ChannelPosts> ChannelsOf(JsonNode fixture) => fixture["channels"]!.AsArray().Select(channel =>
    {
        var definition = OdinSystemSerializer.Deserialize<ChannelDefinition>(channel!["definition"]!.ToJsonString())!;
        definition.DriveAlias = channel["alias"]!.GetValue<Guid>();
        return new ChannelPosts(definition, PageOf(PostsOf(channel)));
    }).ToList();

    /// <summary>How many posts of each channel the page's data has; null for a page without lists of posts</summary>
    private static JsonObject? FirstPostsOf(JsonNode fixture, JsonNode page)
    {
        using var settings = JsonDocument.Parse(SettingsOf(fixture, page));
        var site = settings.RootElement.TryGetProperty("site", out var value) ? SiteReader.Read(value) : null;
        if (PageOutline.At(settings.RootElement, site, page["path"]!.GetValue<string>()) is not { } outline) return null;

        var (together, perChannel) = new PagePosts(ChannelsOf(fixture)).DrawnFirst(outline.AllBlocks);
        JsonObject Counts(Dictionary<ChannelPosts, int> first) =>
            new(first.Select(f => KeyValuePair.Create(f.Key.Channel.DriveAlias.ToString(), (JsonNode?)f.Value)));
        var first = new JsonObject();
        if (together != null) first["posts"] = Counts(together);
        if (perChannel.Count > 0) first["channelPosts"] = Counts(perChannel);
        return first.Count > 0 ? first : null;
    }

    /// <summary>The text of a channel's page, of a post's, or of one of its pictures'</summary>
    private static string PostTextOf(JsonNode fixture, JsonNode page, string slug, string[] post)
    {
        var channel = fixture["channels"]!.AsArray().First(c => c!["definition"]!["slug"]!.GetValue<string>() == slug)!;
        var definition = OdinSystemSerializer.Deserialize<ChannelDefinition>(channel["definition"]!.ToJsonString())!;
        var posts = PostsOf(channel);
        var html = new StringBuilder();
        var service = new HomebaseSsrService(null!, null!, NullLogger<HomebaseSsrService>.Instance);
        if (post.Length == 0)
        {
            service.WriteChannelPostListBody(definition, html, posts.Take(10).ToList());
            return html.ToString();
        }

        var index = posts.FindIndex(p => p.Content.UrlKey == post[0]);
        var opened = page["post"] ?? channel["posts"]![index]!;
        var content = opened["content"]!.ToJsonString();
        foreach (var key in new[] { "dflt_key", "pst_text" })
        {
            if (opened["payloads"]?[key] is { } payload)
            {
                content = HomebaseChannelContentService.Merge(content, payload.Deserialize<JsonElement>()).Json;
            }
        }

        var isPicture = post.Length > 1;
        var written = PostOf(content, opened["userDate"]!.GetValue<long>(), definition);
        service.WritePost(slug, written, html,
            written.Content.IsArticle && !isPicture ? posts.Where((p, i) => i != index && p.Content.IsArticle).Take(3) : [], isPicture);
        return html.ToString();
    }

    internal static ChannelPage PageOf(IReadOnlyList<ChannelPost> posts) => new(Guid.Empty, new QueryBatchResult(), posts);

    private static List<ChannelPost> PostsOf(JsonNode channel) =>
        channel["posts"]!.AsArray().Select(post => PostOf(post!["content"]!.ToJsonString(), post["userDate"]!.GetValue<long>())).ToList();

    private static string? Write(string settings, string path, PageData data)
    {
        using var json = JsonDocument.Parse(settings);
        var site = json.RootElement.TryGetProperty("site", out var value) ? SiteReader.Read(value) : null;
        if (PageOutline.At(json.RootElement, site, path) is not { } page) return null;
        return PageText.Write(page, json.RootElement.TryGetProperty("leadText", out var leadText) ? data with { LeadText = leadText } : data);
    }

    /// <summary>The blocks as the one page of a site, with another page at /other</summary>
    private static string WriteBlocks(string blocks, PageData? data = null) => Write(
        $$$"""{"themeId":"222","site":{"pages":[{"address":"home","blocks":{{{blocks}}}},{"address":"other"}]}}""", "/", data ?? NoData)!;

    private static readonly PageData NoData = new() { Identity = "sam.example", Profile = SiteProfile.Empty };

    private static ChannelPost PostOf(string content, long userDate = 0, ChannelDefinition? channel = null)
    {
        var post = OdinSystemSerializer.Deserialize<PostContent>(content)!;
        post.UserDate = new UnixTimeUtc(userDate);
        return new ChannelPost { FileId = Guid.NewGuid(), Content = post, Channel = channel };
    }

    /// <summary>As sitedata.json has it: sections of files, whose headers have the attributes as JSON</summary>
    private static SiteProfile ProfileOf(JsonObject sections) => SiteProfile.Read(Encoding.UTF8.GetBytes(new JsonArray(sections.Select(section => (JsonNode)new JsonObject
    {
        ["name"] = section.Key,
        ["files"] = new JsonArray(section.Value!.AsArray().Select(attribute => (JsonNode)new JsonObject
        {
            ["header"] = new JsonObject { ["fileMetadata"] = new JsonObject { ["appData"] = new JsonObject { ["content"] = attribute!.ToJsonString() } } }
        }).ToArray())
    }).ToArray()).ToJsonString()));

    private static SiteProfile ProfileOf(object sections) => ProfileOf(JsonSerializer.SerializeToNode(sections)!.AsObject());

    private const string Script = "</p></main><script>alert(1)</script><img src=x onerror=alert(1)>\" onclick='alert(1)' \u2028";

    /// <summary>In every place an owner or visitor can write: nothing of it opens a tag or leaves an attribute</summary>
    [Test]
    public void ScriptsAndHtml_ComeOutAsText()
    {
        var posts = new[]
        {
            new { type = "Article", slug = Script, id = "1", caption = Script, @abstract = Script, primaryMediaFile = new { fileKey = "k", type = "image/png" } }
        };
        var data = new PageData
        {
            Identity = "sam.example",
            Profile = ProfileOf(new Dictionary<string, object>
            {
                ["name"] = new[] { new { data = new { displayName = Script } } },
                ["status"] = new[] { new { data = new { status = Script } } },
                ["short-bio"] = new[] { new { data = new { short_bio = new[] { new { type = "p", children = new object[] { new { text = Script }, new { type = "a", url = $"https://x.example/{Script}", children = new[] { new { text = Script } } } } } } } } },
                ["short-bio-summary"] = new[] { new { data = new { short_bio = Script } } },
                ["long-bio"] = new[] { new { data = new { short_bio = Script, full_bio = Script, experience_link = $"https://x.example/{Script}" } } },
                ["link"] = new[] { new { data = new { link_text = Script, link_target = $"https://x.example/{Script}" } } },
                ["socials"] = new object[] { new { data = new Dictionary<string, string> { [Script] = Script } }, new { data = new { minecraft = Script } } }
            }),
            LeadText = JsonSerializer.SerializeToElement(Script),
            Posts = new PagePosts([new ChannelPosts(new ChannelDefinition { Name = Script, Slug = Script, Description = Script, ShowOnHomePage = true },
                PageOf(posts.Select(post => PostOf(JsonSerializer.Serialize(post))).ToList()))]),
            Connections = [Script],
            Following = [Script]
        };
        var text = JsonSerializer.Serialize(Script);
        var blocks = $$"""
            [{"kind":"heading","text":{{text}}},{"kind":"text","markdown":{{text}}},{"kind":"text","from":"about"},
             {"kind":"text","markdown":{{JsonSerializer.Serialize($"[{Script.Replace("[", "")}](https://x.example/\"onclick='alert(1)')")}}},
             {"kind":"button","label":{{text}},"link":{{JsonSerializer.Serialize($"https://x.example/{Script}")}}},
             {"kind":"details","title":{{text}}},{"kind":"name"},{"kind":"status"},{"kind":"bio"},{"kind":"experience","title":{{text}}},
             {"kind":"social","look":"icons"},{"kind":"social","look":"buttons"},{"kind":"links","include":["own","social"]},
             {"kind":"posts"},{"kind":"posts","look":"rows"},{"kind":"posts","look":"cards"},{"kind":"channels"},{"kind":"channels","look":"buttons"},
             {"kind":"pictures"},{"kind":"connections"}]
            """;

        var html = WriteBlocks(blocks, data);
        Assert.That(html, Does.Contain("&lt;script&gt;"));
        AssertOnlyOurTags(html);

        var old = Write(JsonSerializer.Serialize(new { themeId = "333", leadText = Script, tabsOrder = new[] { Script, "Posts" } }), "/", data);
        AssertOnlyOurTags(old!);
        AssertOnlyOurTags(Write(JsonSerializer.Serialize(new { themeId = "111", tagLine = Script, leadText = Script }), "/", data)!);
    }

    private static void AssertOnlyOurTags(string html)
    {
        var page = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
        foreach (var element in page.Body!.QuerySelectorAll("*"))
        {
            Assert.That(element.LocalName, Is.AnyOf("h1", "h2", "h3", "h4", "p", "a", "ul", "li", "nav", "article", "details", "summary"), html);
            Assert.That(element.Attributes.Select(a => a.Name).Except(["href", "open"]), Is.Empty, element.OuterHtml);
            if (element.GetAttribute("href") is { } href) Assert.That(href, Does.Match("^(https?:|mailto:|/(?!/))"), element.OuterHtml);
        }
    }

    [TestCase("https://x.example/a?b=1&c=2", "https://x.example/a?b=1&amp;c=2")]
    [TestCase("  http://x.example  ", "http://x.example")]
    [TestCase("mailto:me@x.example", "mailto:me@x.example")]
    [TestCase("/", "/")]
    [TestCase("/home", "/")]
    [TestCase("/other", "/other")]
    [TestCase("/nowhere", null)]
    [TestCase("/posts", null)]
    [TestCase("//evil.example", null)]
    [TestCase("/\\evil.example", null)]
    [TestCase("javascript:alert(1)", null)]
    [TestCase("java\nscript:alert(1)", null)]
    [TestCase("data:text/html,x", null)]
    [TestCase("other", null)]
    [TestCase("/other\u2028", "/other")]
    [TestCase("mailto:\u2028x", null)]
    [TestCase("https:///x", null)]
    public void ALink_GoesWhereTheFormatAllowsIt(string link, string? href)
    {
        var json = JsonSerializer.Serialize(link);
        Assert.That(WriteBlocks($$"""[{"kind":"button","label":"Go","link":{{json}}}]"""),
            Is.EqualTo(href == null ? "" : $"<p><a href=\"{href}\">Go</a></p>\n"));

        // in a text its words stay
        if (!link.Any(char.IsWhiteSpace))
        {
            Assert.That(WriteBlocks($$"""[{"kind":"text","markdown":{{JsonSerializer.Serialize($"[Go]({link})")}}}]"""),
                Is.EqualTo(href == null ? "<p>Go</p>\n" : $"<p><a href=\"{href}\">Go</a></p>\n"));
        }
    }

    [TestCase("https://shop.example", "https://shop.example")]
    [TestCase("shop.example/garden", "https://shop.example/garden")]
    [TestCase("shop.example:8443", "https://shop.example:8443")]
    [TestCase("/posts/garden", "/posts/garden")]
    [TestCase("whatsapp:123", "")]
    [TestCase("javascript:alert(1)", null)]
    [TestCase(" data:text/html,x", null)]
    [TestCase("", null)]
    public void AProfileLink_IsCompletedOnASite_AndLeftOutWhenItOpensNothing(string target, string? href)
    {
        var data = NoData with { Profile = ProfileOf(new { link = new[] { new { data = new { link_text = "Shop", link_target = target } } } }) };
        Assert.That(WriteBlocks("""[{"kind":"links"}]""", data),
            Is.EqualTo(href switch { null => "", "" => "<ul><li>Shop</li></ul>\n", _ => $"<ul><li><a href=\"{href}\">Shop</a></li></ul>\n" }));
    }

    [Test]
    public void WhatTheBrowserDrops_IsDroppedHereToo()
    {
        var deep = string.Concat(Enumerable.Repeat("""{"kind":"box","blocks":[""", 6)) + """{"kind":"heading","text":"six"},{"kind":"box","blocks":[{"kind":"heading","text":"seven"}]}""" +
                   string.Concat(Enumerable.Repeat("]}", 6));
        Assert.That(WriteBlocks($"[{deep}]"), Is.EqualTo("<h2>six</h2>\n"));
        Assert.That(WriteBlocks("""
            [{"kind":"html","text":"x"},{"kind":"heading"},{"kind":"heading","text":" "},{"kind":"heading","text":7},{"kind":"details","blocks":[{"kind":"heading","text":"x"}]},
             {"kind":"text"},{"kind":"text","from":"else"},{"kind":"button","label":"x"},{"kind":"button","link":"/"},"heading",null,[],
             {"kind":"heading","text":"\ud800"},{"kind":"posts","title":"News"},{"kind":"connections","title":"People"}]
            """), Is.Empty);
    }

    [TestCase("""{"pages":[]}""")]
    [TestCase("""{"pages":[{"address":"owner"},{"address":"Not One"},{"address":"-x"},{"address":"x\\n"},{}]}""")]
    [TestCase("""{"kind":"page","fileId":"x"}""")]
    [TestCase("\"text\"")]
    [TestCase("null")]
    public void ASiteWithoutAPage_IsNoSite(string site)
    {
        using var json = JsonDocument.Parse(site);
        Assert.That(SiteReader.Read(json.RootElement), Is.Null);
    }

    [Test]
    public void APage_IsFoundAtItsAddress()
    {
        const string settings = """{"themeId":"222","site":{"home":"start","pages":[{"address":"services","blocks":[{"kind":"heading","text":"Services"}]},{"address":"start","blocks":[{"kind":"heading","text":"Start"}]},{"address":"services"}]}}""";
        foreach (var (path, text) in new[] { ("/", "Start"), ("/start", "Start"), ("/services", "Services"), ("/Services", "Services") })
        {
            Assert.That(Write(settings, path, NoData), Is.EqualTo($"<h2>{text}</h2>\n"), path);
        }

        foreach (var path in new[] { "/nowhere", "/services/more", "/about/more", "/card" }) Assert.That(Write(settings, path, NoData), Is.Null, path);

        // the older layout is at the addresses it has none for
        Assert.That(Write(settings, "/about", NoData), Does.Contain("<h1>sam.example</h1>"));
    }

    [Test]
    public void TheSitesColoursAndFonts_AreOnlyTheOnesItCanHave()
    {
        string Colors(string colors) => PageTextLook.Colors(JsonDocument.Parse($$"""{"colors":{{colors}}}""").RootElement);

        Assert.That(Colors("""{"id":"x","light":{"page-background":"1 2 3","foreground":"4 5 6","button":"7 8 9"},"dark":{"page-background":"10 11 12","foreground":"}</style><script>"}}"""),
            Is.EqualTo("\n<style>:root{--page-text-page-background:1 2 3;--page-text-foreground:4 5 6;}:root[data-prefers-dark='1']{--page-text-page-background:10 11 12;}@media (prefers-color-scheme:dark){:root:not([data-prefers-dark]){--page-text-page-background:10 11 12;}}</style>\n"));
        Assert.That(Colors("""{"id":"default","light":{"foreground":"4 5 6"},"dark":{}}"""), Is.Empty);
        Assert.That(Colors("\"x\""), Is.Empty);

        string Main(string style) => PageTextLook.Main("x", SiteReader.Read(JsonDocument.Parse($$"""{"style":{{style}},"pages":[{"address":"home"}]}""").RootElement));
        Assert.That(Main("""{"font":"caveat"}"""), Is.EqualTo("<main id=\"page-text\" data-font=\"caveat\" data-heading-font=\"caveat\">\nx</main>"));
        Assert.That(Main("""{"font":"\"><script>","headingFont":"newsreader"}"""), Is.EqualTo("<main id=\"page-text\" data-heading-font=\"newsreader\">\nx</main>"));
        Assert.That(PageTextLook.Main(" \n"), Is.Empty);
    }

    /// <summary>A browser would load them, and the page has its own</summary>
    [Test]
    public void AFormattedText_HasNoPictures()
    {
        var data = NoData with { Profile = ProfileOf(new Dictionary<string, object>
        {
            ["short-bio"] = new[] { new { data = new { short_bio = JsonNode.Parse("""
                [{"type":"p","children":[{"text":"a > b"}]},{"type":"image","url":"https://x.example/a>b.png"},
                 {"type":"code_block","lang":"svg","children":[{"type":"code_line","children":[{"text":"<svg/>"}]}]}]
                """) } } }
        }) };
        Assert.That(WriteBlocks("""[{"kind":"bio"}]""", data), Does.Contain("a &gt; b").And.Not.Contain("<img").And.Not.Contain("x.example"));
    }
}
