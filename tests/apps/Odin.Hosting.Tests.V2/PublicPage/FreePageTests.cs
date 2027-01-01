#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Autofac;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.YouAuth;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Admin.Tenants;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.PublicPage;
using Odin.Services.PublicPage.FreePage;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// The homepage as a page of the owner's own making (#2433), from the save of the theme to what a visitor gets. Cleaning
/// has its own tests (FreePageCleanerTests).
/// </summary>
/// <remarks>
/// A development host hands "/" to a dev server, so this one maps its pages as production does, with a small client
/// folder of its own.
/// </remarks>
[TestFixture]
public class FreePageTests : V2Fixture
{
    private const string Shell = "the browser app";
    private const string FilesPath = "/api/v2/drives/ec83345a-f6a7-47d4-404e-f8b0f8844caa/files/";

    private const string FarmPage =
        "<!DOCTYPE html><html lang=\"da\"><head><title>Farm</title><style>body { background: url(images/cow.jpg) }</style></head>" +
        "<body><h1>Our farm</h1><img src=\"images/cow.jpg\" alt=\"Cow\"><img src=\"https://tracker.example/p.gif\"><script>alert(1)</script></body></html>";

    private static readonly byte[] Cow = [0xff, 0xd8, 1, 2, 3];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "odin-tests-v2-client", Guid.NewGuid().ToString("N"));

    protected override void ConfigureRootContainer(ContainerBuilder cb)
    {
        foreach (var app in new[] { "owner-app", "public-app", "provisioning-app", "apps/feed", "apps/chat", "apps/community", "apps/web-drop" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, "client", app));
            File.WriteAllText(Path.Combine(folder.FullName, "index.html"),
                $"<html><head><!-- @@identifier-content@@ --></head><body>{Shell}<!-- @@noscript-identifier-content@@ --></body></html>");
        }

        cb.RegisterInstance<IWebHostEnvironment>(new ProductionEnvironment(_root));
    }

    [OneTimeTearDown]
    public void RemoveClientFolder() => Directory.Delete(_root, recursive: true);

    [Test]
    public async Task AVisitorGetsThePageTheOwnerMade()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var cowFile = await UploadFileAsync(owner, Cow);
        var page = await UploadPageAsync(owner, FarmPage, fileList: new[] { new { name = "images/cow.jpg", fileId = cowFile } });
        await ActivateAsync(owner, page);

        using var visitor = Visitor();
        var response = await visitor.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), html);

        var files = $"https://{Identities.Frodo}{FilesPath}";
        Assert.That(HeaderOf(response, "Content-Security-Policy"), Is.EqualTo(
            "sandbox allow-same-origin allow-popups allow-popups-to-escape-sandbox allow-downloads; default-src 'none'; " +
            $"img-src {files} data:; font-src {files} data:; style-src 'unsafe-inline'; " +
            "form-action 'none'; base-uri 'none'; frame-ancestors 'none'"));
        Assert.That(HeaderOf(response, "Referrer-Policy"), Is.EqualTo("no-referrer"));
        Assert.That(HeaderOf(response, "X-Content-Type-Options"), Is.EqualTo("nosniff"));
        Assert.That(HeaderOf(response, "Cache-Control"), Is.EqualTo("no-cache"));
        Assert.That(HeaderOf(response, "Content-Type"), Is.EqualTo("text/html; charset=utf-8"));
        Assert.That(response.Headers.Contains("Set-Cookie"), Is.False);

        var cow = $"{FilesPath}{cowFile}/payload/dflt_key";
        Assert.That(html, Does.Contain("<h1>Our farm</h1>"));
        Assert.That(html, Does.Contain($"<img src=\"{cow}\" alt=\"Cow\">"));
        Assert.That(html, Does.Contain($"url(\"{cow}\")"));
        Assert.That(html, Does.Contain($"<link rel=\"canonical\" href=\"https://{Identities.Frodo}/\">"));
        Assert.That(html, Does.Not.Contain("tracker.example").And.Not.Contain("script").And.Not.Contain(Shell));

        // and the addresses in it are ones a visitor may load
        var picture = await visitor.GetAsync(cow);
        Assert.That(picture.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await picture.Content.ReadAsByteArrayAsync(), Is.EqualTo(Cow));
        Assert.That(HeaderOf(picture, "Content-Type"), Is.EqualTo("image/jpeg"));

        // the same for one who is signed in
        foreach (var path in new[] { "/", cow })
        {
            var signedIn = await visitor.SendAsync(SignInHttp.Request(HttpMethod.Get, Identities.Frodo, path,
                (SignInHttp.OwnerCookie, owner.Token.ToString())));
            Assert.That(await signedIn.Content.ReadAsByteArrayAsync(), Is.EqualTo(await visitor.GetByteArrayAsync(path)), path);
        }
    }

    /// <summary>
    /// What its list names is what the page shows: the next picture of the same name is uploaded while this page is up
    /// </summary>
    [Test]
    public async Task APageKeepsItsFilesUntilTheNextPageIsActive()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var group = Guid.NewGuid();
        var (cow, calf) = (await UploadFileAsync(owner, Cow, group), await UploadFileAsync(owner, [0xff, 0xd8, 4], group));
        var page = await UploadPageAsync(owner, FarmPage, fileList: ListOf(cow), groupId: group);
        var theme = await ActivateAsync(owner, page);
        using var visitor = Visitor();

        var next = await UploadPageAsync(owner, FarmPage, fileList: ListOf(calf), groupId: group);
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain($"{cow}").And.Not.Contain($"{calf}"));
        theme = await ActivateAsync(owner, page, theme);
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain($"{cow}").And.Not.Contain($"{calf}"));
        await ActivateAsync(owner, next, theme);
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain($"{calf}").And.Not.Contain($"{cow}"));

        static object ListOf(Guid file) => new[] { new { name = "images/cow.jpg", fileId = file } };
    }

    /// <summary>More than the payloads one file can have</summary>
    [Test]
    public async Task APageCanHaveTwoHundredFiles()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var files = Enumerable.Range(1, 200).Select(i => new
        {
            name = $"images/{new string('n', 200)} {i}.jpg", fileId = Guid.NewGuid(), type = "image/jpeg", hash = new string('a', 64)
        }).ToList();
        await ActivateAsync(owner, await UploadPageAsync(owner,
            string.Concat(files.Select(file => $"<img src=\"{file.name}\">")), fileList: files));

        using var visitor = Visitor();
        var html = await visitor.GetStringAsync("/");
        Assert.That(files.Where(file => !html.Contains($"<img src=\"{FilesPath}{file.fileId}/payload/dflt_key\">")), Is.Empty);
    }

    [Test]
    public async Task EveryOtherPathStaysTheBrowserApp()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await ActivateAsync(owner, await UploadPageAsync(owner, FarmPage));

        using var visitor = Visitor();
        foreach (var path in new[] { "/about", "/posts", "/links", "/connections", "/preview", "/index", "//" })
        {
            await AssertShellAsync(visitor, path);
        }

        Assert.That(await visitor.GetStringAsync("/ssr/home"), Does.Not.Contain("Our farm"));
        Assert.That(await visitor.GetStringAsync("/?from=mail"), Does.Contain("Our farm"));
    }

    [Test]
    public async Task APageThatDidNotChangeIsNotSentAgain()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var theme = await ActivateAsync(owner, await UploadPageAsync(owner, FarmPage));

        using var visitor = Visitor();
        var version = HeaderOf(await visitor.GetAsync("/"), "ETag");
        Assert.That(version, Does.StartWith("W/\""));

        var again = await GetIfChangedAsync(visitor, version);
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.NotModified));
        Assert.That(await again.Content.ReadAsByteArrayAsync(), Is.Empty);
        Assert.That(HeaderOf(again, "Content-Security-Policy"), Does.StartWith("sandbox"));
        Assert.That((await GetIfChangedAsync(visitor, "\"1\"")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await GetIfChangedAsync(visitor, "nonsense")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        // another page is sent, however soon after, and so is the browser app
        theme = await ActivateAsync(owner, await UploadPageAsync(owner, "<h1>Our shop</h1>"), theme);
        var other = await GetIfChangedAsync(visitor, version);
        Assert.That(other.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await other.Content.ReadAsStringAsync(), Does.Contain("Our shop"));

        await SaveThemeAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts }, theme);
        var app = await GetIfChangedAsync(visitor, HeaderOf(other, "ETag"));
        Assert.That(app.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(app.Headers.Contains("Content-Security-Policy"), Is.False);
    }

    [Test]
    public async Task TheHomepageFollowsTheActiveSite()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        using var visitor = Visitor();

        var theme = await ActivateAsync(owner, await UploadPageAsync(owner, FarmPage));
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Our farm"));

        // another free page
        var shop = await UploadPageAsync(owner, "<h1>Our shop</h1>");
        theme = await ActivateAsync(owner, shop, theme);
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Our shop").And.Not.Contain("Our farm"));

        // a template
        theme = await SaveThemeAsync(owner,
            new { themeId = PublicSiteTheme.VerticalPosts, site = new { version = 1, pages = Array.Empty<object>() }, siteId = Guid.NewGuid() }, theme);
        await AssertShellAsync(visitor, "/");

        // Classic
        theme = await ActivateAsync(owner, shop, theme);
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Our shop"));
        theme = await SaveThemeAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts }, theme);
        await AssertShellAsync(visitor, "/");

        // off, with the page still in the settings, and on again: a site that is off has no page stored
        theme = await ActivateAsync(owner, shop, theme, themeId: PublicSiteTheme.Disabled);
        await AssertShellAsync(visitor, "/");
        Assert.That(await Store.GetAsync(shop), Is.Null);
        await ActivateAsync(owner, shop, theme);
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Our shop"));
    }

    /// <summary>Saves that overtake each other, or a stop between two of them, can leave the page of another site stored</summary>
    [Test]
    public async Task OnlyThePageTheSettingsNameIsSent()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var page = await UploadPageAsync(owner, FarmPage);
        await ActivateAsync(owner, page);
        using var visitor = Visitor();

        await Store.SaveAsync(Guid.NewGuid(), "<h1>Another site</h1>");
        await AssertShellAsync(visitor, "/");
        await Store.SaveAsync(page, "<h1>This site</h1>");
        Assert.That(await visitor.GetStringAsync("/"), Is.EqualTo("<h1>This site</h1>"));
    }

    /// <summary>
    /// The first publish is still cleaning a big page when a second one, of what has changed since, is done. (On a machine
    /// so slow that it isn't, what is asserted holds all the same.)
    /// </summary>
    [Test]
    public async Task ThePublishThatEndsLastDoesNotStoreWhatIsOld([Values] bool isPageMadePrivate)
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var small = await UploadPageAsync(owner, "<h1>Our shop</h1>");
        var big = await UploadPageAsync(owner, FarmPage + string.Concat(Enumerable.Repeat("<li style='color:red;margin:0 0'>a", 13_000)));
        var theme = await SaveThemeAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts });
        using var visitor = Visitor();

        var first = ActivateAsync(owner, big, theme);
        Guid saved;
        while ((saved = (await owner.V1.Drive.GetFileHeader(theme.File)).Content!.FileMetadata.VersionTag) == theme.NewVersionTag)
        {
            await Task.Delay(1);
        }

        if (isPageMadePrivate)
        {
            var version = (await owner.V1.Drive.GetFileHeader(FileOf(big))).Content!.FileMetadata.VersionTag;
            var updated = await owner.V1.Drive.UpdateExistingMetadata(FileOf(big), version, new UploadFileMetadata
            {
                AppData = new() { FileType = FreePages.FileType, Content = "{}" }, AccessControlList = AccessControlList.OwnerOnly
            });
            Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        else
        {
            await ActivateAsync(owner, small, new UploadResult { File = theme.File, NewVersionTag = saved });
        }

        await first;
        if (isPageMadePrivate)
        {
            await AssertShellAsync(visitor, "/");
        }
        else
        {
            Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Our shop"));
        }
    }

    /// <summary>Settings that can't be read say nothing about the page; the next that can do</summary>
    [Test]
    public async Task UnreadableSettingsDoNotTakeThePageDown()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var page = await UploadPageAsync(owner, FarmPage);
        var theme = await ActivateAsync(owner, page);

        theme = await PublicSiteTheme.SetRawAsync(owner, "{ not json", theme);
        await UploadPageAsync(owner, "<h1>Any other file on the drive</h1>");
        Assert.That(await Store.GetAsync(page), Is.Not.Null);

        // nothing is sent that the settings don't name
        using var visitor = Visitor();
        await AssertShellAsync(visitor, "/");
        await ActivateAsync(owner, page, theme);
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Our farm"));
    }

    /// <summary>A read that fails says nothing about the page, which stays; the next publish is right again</summary>
    [Test]
    public async Task APageWhoseDocumentCannotBeReadOnceStaysUp()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var page = await UploadPageAsync(owner, FarmPage);
        var theme = await ActivateAsync(owner, page);
        using var visitor = Visitor();

        var path = await StoredPayloadPathAsync(owner, HomePageApp.HomePageConfigDrive, page, FreePages.DocumentPayloadKey);
        File.Move(path, path + ".away");
        theme = await ActivateAsync(owner, page, theme);
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Our farm"));

        // but another page that can't be read isn't one to show this one for
        var other = await UploadPageAsync(owner, "<h1>Our shop</h1>");
        File.Delete(await StoredPayloadPathAsync(owner, HomePageApp.HomePageConfigDrive, other, FreePages.DocumentPayloadKey));
        theme = await ActivateAsync(owner, other, theme);
        await AssertShellAsync(visitor, "/");

        File.Move(path + ".away", path);
        await ActivateAsync(owner, page, theme);
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Our farm"));
    }

    [Test]
    public async Task ASignInLinkGetsTheBrowserApp()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await ActivateAsync(owner, await UploadPageAsync(owner, FarmPage));
        using var visitor = Visitor();
        await AssertShellAsync(visitor, "/?youauth-logon=sam.dotyou.cloud");
        await AssertShellAsync(visitor, "/?a=b&youauth-logon=");
        Assert.That(await visitor.GetStringAsync("/?youauth=1&prefersDark=1"), Does.Contain("Our farm"));
    }

    [Test]
    public async Task APageThatIsNoLongerPublicIsTakenDown([Values("private", "another type", "a picture", "deleted", "deleted for good")] string change)
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var former = await UploadPageAsync(owner, "<h1>Before</h1>");
        var theme = await ActivateAsync(owner, former);
        var page = await UploadPageAsync(owner, FarmPage);
        await ActivateAsync(owner, page, theme);
        using var visitor = Visitor();

        // the last step of activating: the former page's file goes, which is nothing to this one
        Assert.That((await owner.V1.Drive.SoftDeleteFile(FileOf(former))).IsSuccessStatusCode, Is.True);
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Our farm"));

        if (change == "deleted")
        {
            Assert.That((await owner.V1.Drive.SoftDeleteFile(FileOf(page))).IsSuccessStatusCode, Is.True);
        }
        else if (change == "deleted for good")
        {
            var deleted = await owner.Drives.Writer.HardDeleteBatch(HomePageApp.HomePageConfigDrive.Alias, new HardDeleteBatchRequestV2
            {
                Files = [new FileVersionTagV2 { FileId = page, VersionTag = await VersionTagAsync() }]
            });
            Assert.That(deleted.Content!.Results.Single().ErrorCode, Is.Null);
        }
        else
        {
            var isPrivate = change == "private";
            var version = await UpdateAsync(isPrivate ? AccessControlList.OwnerOnly : AccessControlList.Anonymous, change switch
            {
                "private" => FreePages.FileType,
                "a picture" => FreePages.AssetFileType,
                _ => 7310
            });
            await AssertShellAsync(visitor, "/");

            // and back
            await UpdateAsync(AccessControlList.Anonymous, FreePages.FileType, version);
            Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Our farm"));
            return;
        }

        await AssertShellAsync(visitor, "/");

        async Task<Guid> VersionTagAsync() => (await owner.V1.Drive.GetFileHeader(FileOf(page))).Content!.FileMetadata.VersionTag;

        async Task<Guid> UpdateAsync(AccessControlList visibleTo, int fileType, Guid? version = null)
        {
            var updated = await owner.V1.Drive.UpdateExistingMetadata(FileOf(page), version ?? await VersionTagAsync(), new UploadFileMetadata
            {
                AppData = new() { FileType = fileType, Content = "{}" }, AccessControlList = visibleTo
            });
            Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK), updated.Error?.Content);
            return updated.Content!.NewVersionTag;
        }
    }

    [Test]
    public async Task WithoutSettingsThereIsNoPage()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var theme = await ActivateAsync(owner, await UploadPageAsync(owner, FarmPage));
        var deleted = await owner.V1.Drive.SoftDeleteFile(theme.File);
        Assert.That(deleted.IsSuccessStatusCode, Is.True);

        using var visitor = Visitor();
        await AssertShellAsync(visitor, "/");
    }

    [Test]
    public async Task APlanWithoutAPublicSiteWins()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await ActivateAsync(owner, await UploadPageAsync(owner, FarmPage));
        using var visitor = Visitor();

        var admin = Host.Server.Services.GetRequiredService<ITenantAdmin>();
        await admin.DisablePublicWebPresence(Identities.Frodo);
        try
        {
            Assert.That(await visitor.GetStringAsync("/"), Is.EqualTo(HomebasePublicPageService.NoWebPresenceHtml));
        }
        finally
        {
            await admin.EnablePublicWebPresence(Identities.Frodo);
        }
    }

    /// <summary>Settings too big for the header ride in the theme's payload, as the browser app reads them</summary>
    [Test]
    public async Task SettingsInThePayloadCountToo()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var page = await UploadPageAsync(owner, FarmPage);
        var metadata = PublicSiteTheme.Metadata(PublicSiteTheme.VerticalPosts);
        var settings = new TestPayloadDefinition
        {
            Key = "dflt_key",
            ContentType = "application/json",
            Content = OdinSystemSerializer.Serialize(new { data = ThemeData(page) }).ToUtf8ByteArray()
        };
        var saved = await owner.V1.Drive.UploadNewFile(HomePageApp.HomePageConfigDrive, metadata,
            new UploadManifest { PayloadDescriptors = [settings.ToPayloadDescriptor()] }, [settings]);
        Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        using var visitor = Visitor();
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Our farm"));
    }

    public enum Unpublishable
    {
        Encrypted, OwnerOnly, Connected, SignedInOnly, AnotherFileType, Deleted, NoDocument, NoFileList, BrokenFileList, TooBig, TooTangled, NoSuchFile, NoFileId
    }

    /// <summary>And the page of the site that was active before doesn't stay up in its place</summary>
    [Test]
    public async Task OnlyAPublicPageIsPublished([Values] Unpublishable what)
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var theme = await ActivateAsync(owner, await UploadPageAsync(owner, FarmPage));
        using var visitor = Visitor();
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Our farm"));

        const string secret = "<h1>Not for everyone</h1>";
        var page = what switch
        {
            Unpublishable.Encrypted => await UploadPageAsync(owner, secret, AccessControlList.OwnerOnly, isEncrypted: true),
            Unpublishable.OwnerOnly => await UploadPageAsync(owner, secret, AccessControlList.OwnerOnly),
            Unpublishable.Connected => await UploadPageAsync(owner, secret, AccessControlList.Connected),
            Unpublishable.SignedInOnly => await UploadPageAsync(owner, secret, AccessControlList.Authenticated),
            Unpublishable.AnotherFileType => await UploadPageAsync(owner, secret, fileType: 7310),
            Unpublishable.Deleted => await UploadPageAsync(owner, secret),
            Unpublishable.NoDocument => await UploadPageAsync(owner, secret, documentKey: "other_ky"),
            Unpublishable.NoFileList => await UploadPageAsync(owner, secret, fileListKey: "other_ky"),
            Unpublishable.BrokenFileList => await UploadPageAsync(owner, secret, fileList: "images/cow.jpg"),
            Unpublishable.TooBig => await UploadPageAsync(owner, secret + new string(' ', FreePageCleaner.MaxDocumentBytes)),
            Unpublishable.TooTangled => await UploadPageAsync(owner, secret + "<p>" +
                string.Concat(Enumerable.Range(0, 300).Select(i => $"<b class={i}>").Concat(Enumerable.Repeat("<p>x", 100_000)))),
            _ => Guid.NewGuid()
        };
        if (what == Unpublishable.Deleted)
        {
            Assert.That((await owner.V1.Drive.SoftDeleteFile(FileOf(page))).IsSuccessStatusCode, Is.True);
        }

        theme = what == Unpublishable.NoFileId
            ? await SaveThemeAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts, site = new { kind = "page", fileId = "x" } }, theme)
            : await ActivateAsync(owner, page, theme);

        await AssertShellAsync(visitor, "/");
        Assert.That(await visitor.GetStringAsync("/cdn/sitedata.json"), Does.Contain(theme.File.FileId.ToString()),
            "the settings are published all the same");
    }

    /// <summary>With the caches warm no visit reads the database, with a free page or without one</summary>
    [Test]
    public async Task AVisitReadsNothingFromTheDatabase()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var theme = await SaveThemeAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts });
        using var visitor = Visitor();
        await AssertNoReadsAsync();

        await ActivateAsync(owner, await UploadPageAsync(owner, FarmPage), theme);
        await AssertNoReadsAsync();

        async Task AssertNoReadsAsync()
        {
            var counters = Host.Server.Services.GetRequiredService<DatabaseCounters>();
            await visitor.GetStringAsync("/");
            var before = (counters.NoDbExecuteReaderAsync, counters.NoDbExecuteScalarAsync);
            await visitor.GetStringAsync("/");
            Assert.That((counters.NoDbExecuteReaderAsync, counters.NoDbExecuteScalarAsync), Is.EqualTo(before));
        }
    }

    //

    private FreePageStore Store => Host.GetTenantScope(Identities.Frodo).Resolve<FreePageStore>();

    private static ExternalFileIdentifier FileOf(Guid page) => new() { FileId = page, TargetDrive = HomePageApp.HomePageConfigDrive };

    /// <summary>A browser no one is signed in to: no header of ours</summary>
    private HttpClient Visitor()
    {
        var client = Host.CreateClient();
        client.BaseAddress = new Uri($"https://{Identities.Frodo}/");
        return client;
    }

    private static async Task AssertShellAsync(HttpClient visitor, string path)
    {
        var response = await visitor.GetAsync(path == "//" ? new Uri($"https://{Identities.Frodo}//") : new Uri(path, UriKind.Relative));
        Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain(Shell), path);
        Assert.That(response.Headers.Contains("Content-Security-Policy"), Is.False, path);
        Assert.That(response.Headers.Contains("ETag"), Is.False, path);
    }

    private static async Task<HttpResponseMessage> GetIfChangedAsync(HttpClient visitor, string version)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.TryAddWithoutValidation("If-None-Match", version);
        return await visitor.SendAsync(request);
    }

    private static string HeaderOf(HttpResponseMessage response, string name) =>
        response.Headers.Concat(response.Content.Headers).Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(h => string.Join(" | ", h.Value)).SingleOrDefault() ?? "";

    /// <summary>The page's public copy, as activating it uploads it; without a list of its files, one that is empty</summary>
    private static Task<Guid> UploadPageAsync(OwnerSession owner, string html, AccessControlList? visibleTo = null,
        bool isEncrypted = false, int fileType = FreePages.FileType, string documentKey = FreePages.DocumentPayloadKey,
        object? fileList = null, string fileListKey = FreePages.FileListPayloadKey, Guid? groupId = null) =>
        UploadAsync(owner, fileType, groupId, visibleTo, isEncrypted,
            (documentKey, "text/plain", html.ToUtf8ByteArray()),
            (fileListKey, "application/json", OdinSystemSerializer.Serialize(fileList ?? Array.Empty<object>()).ToUtf8ByteArray()));

    /// <summary>A picture of a page's public copy</summary>
    private static Task<Guid> UploadFileAsync(OwnerSession owner, byte[] picture, Guid? groupId = null) =>
        UploadAsync(owner, FreePages.AssetFileType, groupId, null, false, (FreePages.FilePayloadKey, "image/jpeg", picture));

    private static async Task<Guid> UploadAsync(OwnerSession owner, int fileType, Guid? groupId, AccessControlList? visibleTo,
        bool isEncrypted, params (string Key, string ContentType, byte[] Content)[] contents)
    {
        var iv = isEncrypted ? ByteArrayUtil.GetRndByteArray(16) : Guid.Empty.ToByteArray();
        var payloads = contents.Select(c => new TestPayloadDefinition
        {
            Iv = iv, Key = c.Key, ContentType = c.ContentType, Content = c.Content, Thumbnails = []
        }).ToList();
        var metadata = new UploadFileMetadata
        {
            AllowDistribution = false,
            IsEncrypted = isEncrypted,
            AppData = new() { FileType = fileType, GroupId = groupId, Content = isEncrypted ? null : "{}" },
            AccessControlList = visibleTo ?? AccessControlList.Anonymous
        };
        var response = await owner.V1.Drive.UploadNewFile(HomePageApp.HomePageConfigDrive, metadata,
            new UploadManifest { PayloadDescriptors = payloads.Select(p => p.ToPayloadDescriptor()).ToList() }, payloads);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        return response.Content!.File.FileId;
    }

    private static object ThemeData(Guid page, string themeId = PublicSiteTheme.VerticalPosts) =>
        new { themeId, site = new { kind = "page", fileId = page }, siteId = Guid.NewGuid() };

    private static Task<UploadResult> ActivateAsync(OwnerSession owner, Guid page, UploadResult? theme = null,
        string themeId = PublicSiteTheme.VerticalPosts) => SaveThemeAsync(owner, ThemeData(page, themeId), theme);

    /// <summary>One save of the homepage settings: a new theme file, or a new version of <paramref name="theme"/></summary>
    private static Task<UploadResult> SaveThemeAsync(OwnerSession owner, object data, UploadResult? theme = null) =>
        PublicSiteTheme.SetRawAsync(owner, OdinSystemSerializer.Serialize(new { data }), theme);

    private sealed class ProductionEnvironment(string root) : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "Odin.Hosting";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(root);
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
