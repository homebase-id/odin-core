using System;
using System.Text.Json;
using NUnit.Framework;
using Odin.Core.Serialization;
using Odin.Services.PublicPage.Posts;
using Odin.Services.PublicPage.Seo;

namespace Odin.Services.Tests.PublicPage;

public class PageSeoTests
{
    private const string PageUrl = "https://frodo.dotyou.cloud/posts/blog/trip";

    private static readonly ArticleSeo Article = new()
    {
        Headline = "Trip </script><b>notes</b>",
        Description = "A short abstract",
        Published = new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero),
        Modified = new DateTimeOffset(2026, 3, 2, 11, 30, 0, TimeSpan.Zero),
        AuthorName = "Frodo Baggins",
        AuthorUrl = "https://frodo.dotyou.cloud",
        AuthorSameAs = ["https://mastodon.example/@frodo"],
        WordCount = 420,
        MinutesToRead = 3,
        Section = "Travels"
    };

    [Test]
    public void Article_EmitsArticleOgTwitterAndBlogPosting()
    {
        var html = PageSeo.BuildMetaTags("Frodo | Trip", "A short abstract", "Frodo Baggins", "website",
            PageUrl, new PageImage("https://frodo.dotyou.cloud/thumb.jpg?a=1&b=2", 1200, 630, "The hut at dawn"), Article);

        Assert.That(html, Does.Contain("<meta property='og:type' content='article'/>"));
        Assert.That(html, Does.Contain("<meta property='og:site_name' content='Frodo Baggins'/>"));
        Assert.That(html, Does.Contain("content='https://frodo.dotyou.cloud/thumb.jpg?a=1&amp;b=2'"));
        Assert.That(html, Does.Contain("<meta name='twitter:card' content='summary_large_image'/>"));
        Assert.That(html, Does.Contain("<meta name='twitter:title' content='Frodo | Trip'/>"));
        Assert.That(html, Does.Contain("<meta name='twitter:image'"));
        Assert.That(html, Does.Contain("<meta property='og:image:width' content='1200'/>"));
        Assert.That(html, Does.Contain("<meta property='og:image:height' content='630'/>"));
        Assert.That(html, Does.Contain("<meta property='og:image:alt' content='The hut at dawn'/>"));
        Assert.That(html, Does.Contain("<meta property='article:published_time' content='2026-03-01T10:00:00Z'/>"));
        Assert.That(html, Does.Contain("<meta property='article:modified_time' content='2026-03-02T11:30:00Z'/>"));
        Assert.That(html, Does.Contain("<meta property='article:author' content='https://frodo.dotyou.cloud'/>"));

        var json = html.Substring(html.IndexOf("<script type='application/ld+json'>", StringComparison.Ordinal));
        json = json.Replace("<script type='application/ld+json'>", "");
        json = json.Substring(0, json.IndexOf("</script>", StringComparison.Ordinal));
        // the headline holds </script>; it must not appear raw, and the tag must close only once
        Assert.That(html.Split("</script>").Length, Is.EqualTo(2));

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.That(root.GetProperty("@type").GetString(), Is.EqualTo("BlogPosting"));
        Assert.That(root.GetProperty("headline").GetString(), Is.EqualTo(Article.Headline));
        Assert.That(root.GetProperty("description").GetString(), Is.EqualTo("A short abstract"));
        Assert.That(root.GetProperty("datePublished").GetString(), Is.EqualTo("2026-03-01T10:00:00Z"));
        Assert.That(root.GetProperty("dateModified").GetString(), Is.EqualTo("2026-03-02T11:30:00Z"));
        Assert.That(root.GetProperty("author").GetProperty("name").GetString(), Is.EqualTo("Frodo Baggins"));
        Assert.That(root.GetProperty("author").GetProperty("url").GetString(), Is.EqualTo("https://frodo.dotyou.cloud"));
        Assert.That(root.GetProperty("wordCount").GetInt32(), Is.EqualTo(420));
        Assert.That(root.GetProperty("mainEntityOfPage").GetString(), Is.EqualTo(PageUrl));
        Assert.That(root.GetProperty("author").GetProperty("sameAs")[0].GetString(), Is.EqualTo("https://mastodon.example/@frodo"));
        Assert.That(root.GetProperty("publisher").GetProperty("@type").GetString(), Is.EqualTo("Person"));
        Assert.That(root.GetProperty("publisher").GetProperty("url").GetString(), Is.EqualTo("https://frodo.dotyou.cloud"));
        var image = root.GetProperty("image");
        Assert.That(image.GetProperty("@type").GetString(), Is.EqualTo("ImageObject"));
        Assert.That(image.GetProperty("url").GetString(), Does.StartWith("https://frodo.dotyou.cloud/thumb.jpg"));
        Assert.That(image.GetProperty("width").GetInt32(), Is.EqualTo(1200));
        Assert.That(image.GetProperty("height").GetInt32(), Is.EqualTo(630));
        Assert.That(root.GetProperty("timeRequired").GetString(), Is.EqualTo("PT3M"));
        Assert.That(root.GetProperty("articleSection").GetString(), Is.EqualTo("Travels"));
        Assert.That(root.TryGetProperty("keywords", out _), Is.False);
        Assert.That(root.TryGetProperty("inLanguage", out _), Is.False);
    }

    [Test]
    public void NonArticle_HasNoArticleTagsAndSummaryCardWithoutImage()
    {
        var html = PageSeo.BuildMetaTags("Frodo | About", "Bio", "Frodo Baggins", "profile", "https://frodo.dotyou.cloud/about", null, null);

        Assert.That(html, Does.Contain("<meta property='og:type' content='profile'/>"));
        Assert.That(html, Does.Contain("<meta property='og:site_name' content='Frodo Baggins'/>"));
        Assert.That(html, Does.Contain("<meta name='twitter:card' content='summary'/>"));
        Assert.That(html, Does.Not.Contain("og:image"));
        Assert.That(html, Does.Not.Contain("twitter:image"));
        Assert.That(html, Does.Not.Contain("article:"));
        Assert.That(html, Does.Not.Contain("BlogPosting"));
    }

    [Test]
    public void TitleAndDescription_AreCutAtAWord()
    {
        var title = "Leo counted the same cow four times. He says it's a different cow every time.";
        var description = string.Join(" ", System.Linq.Enumerable.Repeat("moo", 60));

        var html = PageSeo.BuildMetaTags(title, description, "Frodo", "article", PageUrl, null, null);

        Assert.That(html, Does.Contain("<title>Leo counted the same cow four times. He says it&#39;s a…</title>"));
        Assert.That(html, Does.Contain("<meta property='og:title' content='Leo counted the same cow four times. He says it&#39;s a…'/>"));
        var cutDescription = string.Join(" ", System.Linq.Enumerable.Repeat("moo", 39)) + "…";
        Assert.That(html, Does.Contain($"<meta name='description' content='{cutDescription}'/>"));
        Assert.That(html, Does.Contain($"<meta property='og:description' content='{cutDescription}'/>"));
    }

    [TestCase("short", 10, "short")]
    [TestCase("one two three four", 12, "one two…")]
    [TestCase("abcdefghijklmnop", 8, "abcdefg…")]
    [TestCase("abcdef\uD83D\uDE00gh", 8, "abcdef…")]
    [TestCase("ab \uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00", 8, "ab \uD83D\uDE00\uD83D\uDE00…")]
    public void Cut_EndsAtAWordAndNeverSplitsASurrogatePair(string text, int max, string expected)
    {
        var cut = PageSeo.Cut(text, max);

        Assert.That(cut, Is.EqualTo(expected));
        Assert.That(cut.Length, Is.LessThanOrEqualTo(max));
    }

    [Test]
    public void Article_WithoutOptionalFields_OmitsThem()
    {
        var a = new ArticleSeo { Headline = "H", Published = Article.Published, Modified = Article.Modified, AuthorName = "A", AuthorUrl = "https://a" };
        var json = PageSeo.BuildBlogPostingJson(a, PageUrl, null);
        using var doc = JsonDocument.Parse(json);
        Assert.That(doc.RootElement.TryGetProperty("wordCount", out _), Is.False);
        Assert.That(doc.RootElement.TryGetProperty("image", out _), Is.False);
        Assert.That(doc.RootElement.TryGetProperty("description", out _), Is.False);
        Assert.That(doc.RootElement.TryGetProperty("timeRequired", out _), Is.False);
        Assert.That(doc.RootElement.TryGetProperty("articleSection", out _), Is.False);
        Assert.That(doc.RootElement.GetProperty("author").TryGetProperty("sameAs", out _), Is.False);
        var image = JsonDocument.Parse(PageSeo.BuildBlogPostingJson(a, PageUrl, new PageImage("https://a/i.jpg"))).RootElement.GetProperty("image");
        Assert.That(image.GetProperty("url").GetString(), Is.EqualTo("https://a/i.jpg"));
        Assert.That(image.TryGetProperty("width", out _), Is.False);
    }

    [Test]
    public void Rss_ListsItemsAndEscapesText()
    {
        var xml = RssFeed.Build("Frodo & Co", "https://frodo.dotyou.cloud/", "desc", "https://frodo.dotyou.cloud/feed.xml",
        [
            new RssItem("A <b> post", "https://frodo.dotyou.cloud/posts/blog/a", "file-1", "abstract", Article.Published)
        ]);

        var doc = new System.Xml.XmlDocument();
        doc.LoadXml(xml);
        Assert.That(doc.SelectSingleNode("/rss/channel/title")!.InnerText, Is.EqualTo("Frodo & Co"));
        Assert.That(doc.SelectSingleNode("/rss/channel/item/title")!.InnerText, Is.EqualTo("A <b> post"));
        Assert.That(doc.SelectSingleNode("/rss/channel/item/link")!.InnerText, Is.EqualTo("https://frodo.dotyou.cloud/posts/blog/a"));
        Assert.That(doc.SelectSingleNode("/rss/channel/item/pubDate")!.InnerText, Is.EqualTo("Sun, 01 Mar 2026 10:00:00 GMT"));
        // a stable id, so an edited slug does not show the post again
        Assert.That(doc.SelectSingleNode("/rss/channel/item/guid")!.InnerText, Is.EqualTo("file-1"));
        Assert.That(doc.SelectSingleNode("/rss/channel/item/guid/@isPermaLink")!.Value, Is.EqualTo("false"));
    }

    [Test]
    public void Rss_EscapesLinkSegmentsAndDropsCharactersXmlCannotHold()
    {
        var link = RssFeed.PostUrl("frodo.dotyou.cloud", "my blog", "a<b>&c?d#e/f");
        Assert.That(link, Is.EqualTo("https://frodo.dotyou.cloud/posts/my%20blog/a%3Cb%3E%26c%3Fd%23e%2Ff"));

        var xml = RssFeed.Build("Frodo\u0001", "https://frodo.dotyou.cloud/", "desc\u0008", "https://frodo.dotyou.cloud/feed.xml",
        [
            new RssItem("Bad\u0000 \uFFFE title \uD83D\uDE00 \uD800", link, "file-1", "abs\u001Ftract\ttab", Article.Published)
        ]);

        var doc = new System.Xml.XmlDocument();
        doc.LoadXml(xml);
        Assert.That(doc.SelectSingleNode("/rss/channel/title")!.InnerText, Is.EqualTo("Frodo"));
        Assert.That(doc.SelectSingleNode("/rss/channel/description")!.InnerText, Is.EqualTo("desc"));
        Assert.That(doc.SelectSingleNode("/rss/channel/item/title")!.InnerText, Is.EqualTo("Bad  title \uD83D\uDE00 "));
        Assert.That(doc.SelectSingleNode("/rss/channel/item/description")!.InnerText, Is.EqualTo("abstract\ttab"));
        Assert.That(doc.SelectSingleNode("/rss/channel/item/link")!.InnerText, Is.EqualTo(link));
    }

    [TestCase("""{"words":420.6}""", 420)]
    [TestCase("""{"words":"many"}""", null)]
    [TestCase("""{"words":1e30}""", null)]
    [TestCase("[]", null)]
    public void ReadingTimeStats_InAnyShape_DoesNotFailThePost(string stats, int? expected)
    {
        var json = $$"""{"caption":"Trip","type":"Article","readingTimeStats":{{stats}}}""";

        var content = OdinSystemSerializer.Deserialize<PostContent>(json)!;

        Assert.That(content.Caption, Is.EqualTo("Trip"));
        Assert.That(content.WordCount, Is.EqualTo(expected));
    }

    [TestCase("""{"minutes":2.4}""", 2)]
    [TestCase("""{"minutes":"two"}""", null)]
    [TestCase("""{"words":420}""", null)]
    public void ReadingTimeStats_Minutes(string stats, int? expected)
    {
        var content = OdinSystemSerializer.Deserialize<PostContent>($$"""{"caption":"Trip","readingTimeStats":{{stats}}}""")!;
        Assert.That(content.ReadingMinutes, Is.EqualTo(expected));
    }

    [Test]
    public void ReadingTimeStats_Missing_HasNoWordCount()
    {
        var content = OdinSystemSerializer.Deserialize<PostContent>("""{"caption":"Trip"}""")!;
        Assert.That(content.WordCount, Is.Null);
    }

    [TestCase("/posts/blog/", "/posts/blog")]
    [TestCase("/", "/")]
    [TestCase("", "/")]
    [TestCase(null, "/")]
    [TestCase("/posts/ssr", "/posts/ssr")]
    public void CanonicalPath_HasNoTrailingSlash(string path, string expected)
    {
        Assert.That(Odin.Services.PublicPage.SsrUrlHelper.CanonicalPath(path), Is.EqualTo(expected));
    }

    [TestCase("/ssr", "", "/")]
    [TestCase("/ssr/", "", "/")]
    [TestCase("/ssr/home", "", "/")]
    [TestCase("/ssr/home/", "?a=1", "/?a=1")]
    [TestCase("/SSR/about", "", "/about")]
    [TestCase("/ssr/about", "?a=1&b=x", "/about?a=1&b=x")]
    [TestCase("/ssr/posts/blog/ssr-tips/", "", "/posts/blog/ssr-tips")]
    [TestCase("/ssr/posts/x/y", "", "/posts/x/y")]
    [TestCase("/ssr/posts/x/a b", "", "/posts/x/a%20b")]
    [TestCase("/ssr//evil.example", "", "/evil.example")]
    [TestCase("/ssr///evil.example", "", "/evil.example")]
    [TestCase("/ssr/\\evil.example", "", "/%5Cevil.example")]
    public void AnOldSsrAddress_IsThePageOnThisHost(string path, string query, string expected)
    {
        var request = new Microsoft.AspNetCore.Http.DefaultHttpContext().Request;
        request.Path = path;
        request.QueryString = new Microsoft.AspNetCore.Http.QueryString(query);
        Assert.That(Odin.Services.PublicPage.SsrUrlHelper.FromSsr(request), Is.EqualTo(expected));
    }

    // Like the sitemap, the feed is served to anonymous callers; without this the
    // request runs with no permissions context and the feed comes back empty.
    [TestCase("/feed.xml", true)]
    [TestCase("/sitemap.xml", true)]
    [TestCase("/posts", false)]
    [TestCase("/api/v2/drives", false)]
    public void SeoFiles_AreAllowedPublicPaths(string path, bool isAllowed)
    {
        Assert.That(Odin.Services.PublicPage.HomebasePublicPageService.IsAllowedPath(path), Is.EqualTo(isAllowed));
    }
}
