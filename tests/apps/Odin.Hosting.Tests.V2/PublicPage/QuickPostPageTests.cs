#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;
using Odin.Core.Serialization;
using Odin.Core.Time;
using Odin.Hosting.Tests;
using Odin.Hosting.Tests._Universal.ApiClient.Drive;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Authorization.Acl;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.PublicPage;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// A quick post, made the way the feed app makes it, is rendered on the server like an article: at the URL the
/// sitemap lists, for the public page (humans and link previews) and the bot SSR route.
/// </summary>
[TestFixture]
public class QuickPostPageTests : V2Fixture
{
    private const int PostFileType = 101;
    private const int ChannelDefinitionFileType = 103;
    private const string ChannelSlug = "public-posts";
    private const string PhotoKey = "pst_mdi0";

    private UniversalDriveApiClient _drive = null!;
    private TargetDrive _channelDrive = null!;

    [SetUp]
    public async Task CreateChannel()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        // a home with no theme counts as a disabled public site (#2288)
        await PublicSiteTheme.SetAsync(owner, PublicSiteTheme.VerticalPosts);
        _drive = owner.V1.Drive;
        _channelDrive = new TargetDrive { Alias = Guid.NewGuid(), Type = SystemDriveConstants.ChannelDriveType };
        await owner.Admin.CreateDrive(_channelDrive, "Public posts", allowAnonymousReads: true);
        await Upload(ChannelDefinitionFileType, null, null,
            OdinSystemSerializer.Serialize(new { name = "Public posts", slug = ChannelSlug, description = "", showOnHomePage = true }));
    }

    [Test]
    public async Task TextOnlyQuickPost_RendersItsText()
    {
        var caption = "Leo counted the same cow four times. He says it's a different cow every time.";
        await UploadQuickPost(caption, withPhoto: false);
        var key = await SitemapKey();

        var page = await PublicPage($"/posts/{ChannelSlug}/{key}");
        AssertPostHead(page, "Leo counted the same cow four times. He says it's a…", caption);
        Assert.That(page, Does.Contain($"<h1>{Enc(caption)}</h1>"));
        Assert.That(page, Does.Contain($"og:image' content='https://{Identities.Frodo}/pub/image.jpg'"));
        Assert.That(page, Does.Not.Contain("<p>nb</p>"));
        Assert.That(page, Does.Not.Contain("<p></p>"));
        Assert.That(page, Does.Not.Contain("BlogPosting"));

        var ssr = await Get($"/ssr/posts/{ChannelSlug}/{key}");
        AssertPostHead(ssr, $"{Identities.Frodo} | Leo counted the same cow four times.…", caption);
        Assert.That(ssr, Does.Contain($"<h1>{Enc(caption)}</h1>"));
        Assert.That(ssr, Does.Not.Contain("BlogPosting"));
        Assert.That(ssr, Does.Not.Contain("<p>nb</p>"));
        Assert.That(ssr, Does.Not.Contain("<p></p>"));
    }

    [Test]
    public async Task QuickPostWithPhoto_HasThePhotoAsItsImage()
    {
        var caption = "Lake swim before breakfast";
        var fileId = await UploadQuickPost(caption, withPhoto: true);
        var key = await SitemapKey();

        var page = await PublicPage($"/posts/{ChannelSlug}/{key}");
        AssertPostHead(page, caption, caption);
        Assert.That(page, Does.Match($"og:image' content='[^']*fileId={fileId}&amp;payloadKey={PhotoKey}&amp;width=400&amp;height=400"));
        AssertImageMeta(page, caption);

        var ssr = await Get($"/ssr/posts/{ChannelSlug}/{key}");
        AssertPostHead(ssr, $"{Identities.Frodo} | {caption}", caption);
        Assert.That(ssr, Does.Match($"og:image' content='[^']*fileId={fileId}&amp;payloadKey={PhotoKey}&amp;width=400&amp;height=400"));
        AssertImageMeta(ssr, caption);
    }

    private static void AssertImageMeta(string html, string alt)
    {
        Assert.That(html, Does.Contain("<meta property='og:image:width' content='400'/>"));
        Assert.That(html, Does.Contain("<meta property='og:image:height' content='400'/>"));
        Assert.That(html, Does.Contain($"<meta property='og:image:alt' content='{Enc(alt)}'/>"));
    }

    [Test]
    public async Task Article_RendersAsBefore()
    {
        var id = Guid.NewGuid();
        await Upload(PostFileType, [id], ToGuidId("our-mountain-week"),
            OdinSystemSerializer.Serialize(new
            {
                id = id.ToString("N"), slug = "our-mountain-week", type = "Article", caption = "Our mountain week",
                @abstract = "Seven days, one hut", body = """[{"type":"p","children":[{"text":"The body"}]}]"""
            }));
        Assert.That(await SitemapKey(), Is.EqualTo("our-mountain-week"));

        var page = await PublicPage($"/posts/{ChannelSlug}/our-mountain-week");
        AssertPostHead(page, "Our mountain week", "Seven days, one hut");
        AssertArticleHead(page);

        var ssr = await Get($"/ssr/posts/{ChannelSlug}/our-mountain-week");
        Assert.That(ssr, Does.Contain($"<title>{Identities.Frodo} | Our mountain week</title>"));
        Assert.That(ssr, Does.Contain("<meta name='description' content='Seven days, one hut'/>"));
        AssertArticleHead(ssr);
        Assert.That(ssr, Does.Contain("<p>The body</p>"));
    }

    [Test]
    public async Task Sitemap_HomeAndChannelPages_AreAsRecentAsTheirLatestPost()
    {
        await UploadQuickPost("Older", withPhoto: false);
        await UploadQuickPost("Newer", withPhoto: false);

        var sitemap = await Get("/sitemap.xml");
        string LastMod(string locPattern) =>
            Regex.Match(sitemap, $"<loc>{locPattern}</loc>\\s*<lastmod>([^<]+)</lastmod>").Groups[1].Value;

        var posts = Regex.Matches(sitemap, $"<loc>[^<]*/posts/{ChannelSlug}/[^<]+</loc>\\s*<lastmod>([^<]+)</lastmod>");
        Assert.That(posts.Count, Is.EqualTo(2), sitemap);
        var latest = posts.Select(m => m.Groups[1].Value).Max();
        Assert.That(LastMod($"https://{Regex.Escape(Identities.Frodo)}/"), Is.EqualTo(latest), sitemap);
        Assert.That(LastMod($"https://{Regex.Escape(Identities.Frodo)}/posts/{ChannelSlug}"), Is.EqualTo(latest), sitemap);
        Assert.That(LastMod($"https://{Regex.Escape(Identities.Frodo)}/posts"), Is.EqualTo(latest), sitemap);
        // no date is known for these, so none is given
        foreach (var path in new[] { "about", "links", "connections" })
        {
            Assert.That(sitemap, Does.Match($"<loc>https://{Regex.Escape(Identities.Frodo)}/{path}</loc>\\s*<changefreq>"));
        }
    }

    [Test]
    public async Task Sitemap_WithoutPosts_GivesNoLastMod()
    {
        Assert.That(await Get("/sitemap.xml"), Does.Contain($"/posts/{ChannelSlug}</loc>").And.Not.Contain("<lastmod>"));
    }

    [Test]
    public async Task Links_GoToTheRealPages_NotTheirSsrDuplicates()
    {
        await UploadQuickPost("Older", withPhoto: false);
        await UploadQuickPost("Newer", withPhoto: false);
        var key = await SitemapKey();

        foreach (var path in new[] { "/", "/about", "/links", "/connections", "/posts", $"/posts/{ChannelSlug}", $"/posts/{ChannelSlug}/{key}" })
        {
            foreach (var html in new[] { await PublicPage(path), await Get($"/ssr{path}") })
            {
                Assert.That(html, Does.Not.Contain("/ssr"), path);
                Assert.That(html, Does.Contain("<a href='/about'>About me</a>"), path);
                Assert.That(html, Does.Contain($"<link rel='canonical' href='https://{Identities.Frodo}{path}' />"), path);
            }
        }

        Assert.That(await Get("/ssr/about"), Does.Contain("<link rel='alternate' type='application/rss+xml'"));
        Assert.That(await PublicPage($"/posts/{ChannelSlug}"), Does.Contain($"<a href=\"/posts/{ChannelSlug}/{key}\">"));
    }

    [Test]
    public async Task SeeMore_LeavesOutThePostItself()
    {
        await UploadQuickPost("Older", withPhoto: false);
        await UploadQuickPost("Newer", withPhoto: false);
        var keys = await SitemapKeys();
        Assert.That(keys, Has.Count.EqualTo(2));

        // the newest post, the only one with another before it, comes first
        var page = await PublicPage($"/posts/{ChannelSlug}/{keys[0]}");
        Assert.That(page, Does.Contain("See More (1 posts)"));
        Assert.That(page, Does.Contain($"/posts/{ChannelSlug}/{keys[1]}\">Older</a>"));
        Assert.That(page, Does.Not.Contain($"/posts/{ChannelSlug}/{keys[0]}\">"));
    }

    [TestCase("/about", "?utm_source=x", "/about")]
    [TestCase("/about/", "", "/about")]
    [TestCase("/", "?a=1", "/")]
    [TestCase("/posts/ssr-tips/", "", "/posts/ssr-tips")]
    public async Task Canonical_IsThePageWithoutItsQueryOrTrailingSlash(string path, string query, string expected)
    {
        var page = await PublicPage(path, path.StartsWith("/posts/") ? 404 : 200, query: query);
        Assert.That(page, Does.Contain($"<link rel='canonical' href='https://{Identities.Frodo}{expected}' />"));
        Assert.That(page, Does.Contain($"<meta property='og:url' content='https://{Identities.Frodo}{expected}'/>"));
    }

    [TestCase("/", true)]
    [TestCase("/about", true)]
    [TestCase("/about/", true)]
    [TestCase("/links", true)]
    [TestCase("/posts", true)]
    [TestCase("/connections", true)]
    [TestCase("/about/nope", false)]
    [TestCase("/nope-not-real", false)]
    [TestCase("/llms.txt", false)]
    [TestCase("/home", false)]
    [TestCase("/card", false)]
    [TestCase("/preview", false)]
    public async Task OnlyKnownPages_AreIndexed(string path, bool indexed)
    {
        var page = await PublicPage(path);
        Assert.That(page, Does.Contain($"<meta name='robots' content='{(indexed ? "index, follow" : "noindex, nofollow")}' />"));
    }

    [Test]
    public async Task UnknownChannel_IsNotFound_AndThePublicPageStillServesTheApp()
    {
        foreach (var path in new[] { "/posts/nope-channel", $"/posts/{Guid.NewGuid()}" })
        {
            var page = await PublicPage(path, StatusCodes.Status404NotFound);
            Assert.That(page, Does.StartWith("<html><head>"), path);
            Assert.That(page, Does.Contain("<meta name='robots' content='noindex, nofollow' />"), path);

            await Get($"/ssr{path}", HttpStatusCode.NotFound);
        }
    }

    [Test]
    public async Task Channel_IsFoundByItsSlugInAnyCase_OrItsDriveAlias()
    {
        await UploadQuickPost("A post that exists", withPhoto: false);

        foreach (var key in new[] { ChannelSlug, ChannelSlug.ToUpperInvariant(), _channelDrive.Alias.ToString(), _channelDrive.Alias.Value.ToString("D") })
        {
            var page = await PublicPage($"/posts/{key}");
            Assert.That(page, Does.Contain("<title>Public posts</title>"), key);
            foreach (var html in new[] { page, await Get($"/ssr/posts/{key}") })
            {
                Assert.That(html, Does.Contain("<h1>Public posts</h1>").And.Contain("A post that exists"), key);
            }
        }
    }

    [Test]
    public async Task PostThatFailsToRender_IsNotTakenOutOfTheIndex()
    {
        await Upload(PostFileType, null, ToGuidId("broken"), "not json");
        ExpectErrorLogEvent("Failed deserializing post content from header");
        ExpectErrorLogEvent("Failed to parse post");

        var page = await PublicPage($"/posts/{ChannelSlug}/broken");
        Assert.That(page, Does.Contain("<meta name='robots' content='index, follow' />"));
    }

    [Test]
    public async Task PostsPage_WithAnUnreadableChannel_KeepsItsHead()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        _channelDrive = new TargetDrive { Alias = Guid.NewGuid(), Type = SystemDriveConstants.ChannelDriveType };
        await owner.Admin.CreateDrive(_channelDrive, "Broken", allowAnonymousReads: true);
        await Upload(ChannelDefinitionFileType, null, null, "not json");
        ExpectErrorLogEvent("Failed loading the channels for the posts page", count: 2);

        foreach (var html in new[] { await PublicPage("/posts"), await Get("/ssr/posts") })
        {
            Assert.That(html, Does.Contain($"<title>{Identities.Frodo} | Posts</title>"));
        }
    }

    [Test]
    public async Task PostsPage_ListsTheChannels()
    {
        foreach (var html in new[] { await PublicPage("/posts"), await Get("/ssr/posts") })
        {
            Assert.That(html, Does.Contain($"<title>{Identities.Frodo} | Posts</title>"));
            Assert.That(html, Does.Contain($"<h1><a href='/posts/{ChannelSlug}'>Public posts</a></h1>"));
        }
    }

    [Test]
    public async Task PostWithoutACaption_IsTitledByItsChannel()
    {
        await UploadQuickPost("", withPhoto: true);
        var key = await SitemapKey();

        foreach (var html in new[] { await PublicPage($"/posts/{ChannelSlug}/{key}"), await Get($"/ssr/posts/{ChannelSlug}/{key}") })
        {
            Assert.That(html, Does.Contain($"<title>{Identities.Frodo} | Public posts</title>"));
        }
    }

    [Test]
    public async Task ImageUrls_KeepTheRequestPort()
    {
        var fileId = await UploadQuickPost("Lake swim before breakfast", withPhoto: true);
        var key = await SitemapKey();
        var host = new HostString(Identities.Frodo, 8443);

        var page = await PublicPage($"/posts/{ChannelSlug}/{key}", host: host);
        Assert.That(page, Does.Match($"og:image' content='https://{Regex.Escape(host.Value!)}/[^']*fileId={fileId}"));

        var profile = await PublicPage("/about", host: host);
        Assert.That(profile, Does.Contain($"og:image' content='https://{host.Value}/pub/image.jpg'"));
    }

    [Test]
    public async Task UnknownPost_IsNotFound_AndThePublicPageStillServesTheApp()
    {
        await UploadQuickPost("A post that exists", withPhoto: false);

        foreach (var path in new[] { $"/posts/{ChannelSlug}/no-such-post", "/posts/no-such-channel/no-such-post" })
        {
            var page = await PublicPage(path, StatusCodes.Status404NotFound);
            Assert.That(page, Does.StartWith("<html><head>"), path);
            Assert.That(page, Does.Contain("<noscript>"), path);

            await Get($"/ssr{path}", HttpStatusCode.NotFound);
        }
    }

    [Test]
    public async Task PostTheVisitorMayNotSee_AnswersLikeAnUnknownPost()
    {
        var id = Guid.NewGuid();
        await Upload(PostFileType, [id], ToGuidId("for-friends"),
            OdinSystemSerializer.Serialize(new { id = id.ToString("N"), slug = "for-friends", type = "Article", caption = "For friends" }),
            SecurityGroupType.Connected);
        const string unknown = $"{ChannelSlug}/no-such-post";
        var unknownPage = await PublicPage($"/posts/{unknown}", StatusCodes.Status404NotFound);
        var unknownSsr = await Get($"/ssr/posts/{unknown}", HttpStatusCode.NotFound);
        Assert.That(unknownPage, Does.Contain("<meta name='robots' content='noindex, nofollow' />"));

        Assert.Multiple(async () =>
        {
            // by slug, by id, and any post on a drive the visitor can't read
            foreach (var key in new[] { $"{ChannelSlug}/for-friends", $"{ChannelSlug}/{id:N}", $"{Guid.NewGuid():N}/no-such-post" })
            {
                var page = await PublicPage($"/posts/{key}", StatusCodes.Status404NotFound);
                Assert.That(page.Replace(key, unknown), Is.EqualTo(unknownPage), key);
                Assert.That(await Get($"/ssr/posts/{key}", HttpStatusCode.NotFound), Is.EqualTo(unknownSsr), key);
            }
        });
    }

    private static void AssertArticleHead(string html)
    {
        Assert.That(html, Does.Contain("og:type' content='article'"));
        Assert.That(html, Does.Contain("<meta property='article:published_time'"));
        Assert.That(html, Does.Contain("<meta property='article:modified_time'"));
        Assert.That(html, Does.Contain($"<meta property='article:author' content='https://{Identities.Frodo}'/>"));
        Assert.That(html, Does.Contain("\"@type\":\"BlogPosting\""));
        Assert.That(html, Does.Contain("\"articleSection\":\"Public posts\""));
        Assert.That(html, Does.Contain($"\"publisher\":{{\"@type\":\"Person\""));
        Assert.That(html, Does.Contain("<meta name='twitter:card' content='summary_large_image'/>"));
    }

    private static void AssertPostHead(string html, string title, string description)
    {
        Assert.That(html, Does.Contain($"<title>{Enc(title)}</title>"));
        Assert.That(html, Does.Contain($"<meta name='description' content='{Enc(description)}'/>"));
        Assert.That(html, Does.Contain("og:type' content='article'"));
    }

    private static string Enc(string s) => WebUtility.HtmlEncode(s);

    /// <summary>The key of the one post the sitemap lists</summary>
    private async Task<string> SitemapKey() => (await SitemapKeys())[0];

    /// <summary>The keys of the posts the sitemap lists, newest first</summary>
    private async Task<List<string>> SitemapKeys()
    {
        var sitemap = await Get("/sitemap.xml");
        var keys = Regex.Matches(sitemap, $"<loc>[^<]*/posts/{ChannelSlug}/([^<]+)</loc>").Select(m => m.Groups[1].Value).ToList();
        Assert.That(keys, Is.Not.Empty, sitemap);
        return keys;
    }

    /// <summary>
    /// The public page (the index the browser app and link previews get) for <paramref name="path"/>, written as the
    /// host's catch-all does. Called directly: in Development the test host proxies that route to a dev server.
    /// </summary>
    private async Task<string> PublicPage(string path, int status = StatusCodes.Status200OK, HostString? host = null,
        string query = "")
    {
        var indexFile = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.html");
        await File.WriteAllTextAsync(indexFile,
            "<html><head><!-- @@identifier-content@@ --></head><body><noscript><!-- @@noscript-identifier-content@@ --></noscript></body></html>");

        await using var scope = Host.GetTenantScope(Identities.Frodo).BeginLifetimeScope();
        var http = new DefaultHttpContext { RequestServices = new AutofacServiceProvider(scope) };
        http.Request.Scheme = "https";
        http.Request.Host = host ?? new HostString(Identities.Frodo);
        http.Request.Path = path;
        http.Request.QueryString = new QueryString(query);
        http.Response.Body = new MemoryStream();
        scope.Resolve<IHttpContextAccessor>().HttpContext = http;

        var odinContext = scope.Resolve<IOdinContext>();
        var anonymous = await scope.Resolve<LinkPreviewAuthenticationService>().GetDotYouContextAsync(odinContext);
        odinContext.Caller = anonymous.Caller;
        odinContext.SetPermissionContext(anonymous.PermissionsContext);

        await scope.Resolve<HomebasePublicPageService>().WriteIndexFileAsync(indexFile, odinContext);
        File.Delete(indexFile);
        var body = Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        Assert.That(http.Response.StatusCode, Is.EqualTo(status), $"{path}: {body}");
        return body;
    }

    private async Task<string> Get(string path, HttpStatusCode status = HttpStatusCode.OK)
    {
        using var client = Host.CreateAnonymousClient(Identities.Frodo);
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(status), $"{path}: {body}");
        return body;
    }

    /// <summary>As usePostComposer and PostUploadHelpers write it: id and slug one new id, tagged with it, unique id from the slug</summary>
    private async Task<Guid> UploadQuickPost(string caption, bool withPhoto)
    {
        var id = Guid.NewGuid().ToString("N");
        var content = OdinSystemSerializer.Serialize(new
        {
            type = "Tweet", caption, id, slug = id, channelId = _channelDrive.Alias.Value.ToString("N"),
            primaryMediaFile = withPhoto ? new { fileKey = PhotoKey, type = "image/png" } : null
        });

        if (!withPhoto)
        {
            return await Upload(PostFileType, [Guid.Parse(id)], ToGuidId(id), content);
        }

        var photo = new TestPayloadDefinition
        {
            Key = PhotoKey,
            ContentType = "image/png",
            Content = TestMedia.ThumbnailBytes400,
            Thumbnails = [new ThumbnailContent { PixelWidth = 400, PixelHeight = 400, ContentType = "image/png", Content = TestMedia.ThumbnailBytes400 }]
        };
        var response = await _drive.UploadNewFile(_channelDrive, Metadata(PostFileType, [Guid.Parse(id)], ToGuidId(id), content),
            new UploadManifest { PayloadDescriptors = [photo.ToPayloadDescriptor()] }, [photo]);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return response.Content!.File.FileId;
    }

    private async Task<Guid> Upload(int fileType, List<Guid>? tags, Guid? uniqueId, string content,
        SecurityGroupType visibleTo = SecurityGroupType.Anonymous)
    {
        var response = await _drive.UploadNewMetadata(_channelDrive, Metadata(fileType, tags, uniqueId, content, visibleTo));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return response.Content!.File.FileId;
    }

    private static UploadFileMetadata Metadata(int fileType, List<Guid>? tags, Guid? uniqueId, string content,
        SecurityGroupType visibleTo = SecurityGroupType.Anonymous) => new()
    {
        AllowDistribution = false,
        IsEncrypted = false,
        AppData = new()
        {
            Tags = tags,
            UniqueId = uniqueId,
            Content = content,
            FileType = fileType,
            UserDate = fileType == PostFileType ? UnixTimeUtc.Now() : null
        },
        AccessControlList = new AccessControlList { RequiredSecurityGroup = visibleTo }
    };

    /// <summary>js-lib's toGuidId</summary>
    private static Guid ToGuidId(string input) => new(Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(input))));
}
