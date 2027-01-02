#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Time;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.Tests.V2.YouAuth;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Contacts;
using Odin.Services.Drives;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Membership.Connections;
using Odin.Services.Optimization.Cdn;
using Odin.Services.Profile;
using Odin.Services.PublicPage;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// The text of a public page (#2440) from what the owner saved to what a request without scripts gets. What the text of
/// each block and layout is has its own tests (PageTextTests).
/// </summary>
[TestFixture]
public class PageTextPageTests : PublicPageFixture
{
    private const int PostFileType = 101;
    private const int ChannelDefinitionFileType = 103;

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    private static readonly object Bakery = new
    {
        home = "home",
        style = new { font = "montserrat" },
        top = new object[] { new { kind = "menu" } },
        pages = new object[]
        {
            new
            {
                address = "home", title = "Home",
                blocks = new object[]
                {
                    new { kind = "heading", level = "title", text = "Fresh bread & cake" },
                    new { kind = "text", markdown = "Baked on **stone**, see [what we bake](/services)." },
                    new { kind = "posts", look = "cards", title = "News" }
                }
            },
            new { address = "services", title = "Services", blocks = new object[] { new { kind = "heading", text = "What we bake" }, new { kind = "connections" } } },
            new { address = "owner", title = "Taken", blocks = new object[] { new { kind = "heading", text = "Never shown" } } }
        }
    };

    private static object Settings(object site) => new { themeId = PublicSiteTheme.VerticalPosts, site };

    [Test]
    public async Task APageOfASite_HasItsText_IsInTheSitemap_AndMayBeIndexed()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSettingsAsync(owner, Settings(Bakery));
        using var visitor = Visitor();

        var home = await visitor.GetStringAsync("/");
        Assert.That(home, Does.Contain("""
            <main id="page-text" data-font="montserrat" data-heading-font="montserrat">
            <nav><a href="/">Home</a> <a href="/services">Services</a></nav>
            <h1>Fresh bread &amp; cake</h1>
            <p>Baked on stone, see <a href="/services">what we bake</a>.</p>
            </main>
            """.ReplaceLineEndings("\n").TrimEnd()), "and the list with nothing in it goes with its title");
        Assert.That(home, Does.Not.Contain("noscript").And.EndWith($"</script>{Shell}</body></html>"));

        var services = await visitor.GetStringAsync("/services");
        Assert.That(services, Does.Contain("<h2>What we bake</h2>").And.Contain("<meta name='robots' content='index, follow' />"));
        foreach (var (path, title) in new[] { ("/", "Homebase.id"), ("/home", "Homebase.id"), ("/services", "Services") })
        {
            Assert.That(await visitor.GetStringAsync(path), Does.Contain($"<title>{Identities.Frodo} | {title}</title>"), path);
        }

        foreach (var nowhere in new[] { "/nowhere", "/owner-of-it", "/services/more" })
        {
            var response = await visitor.GetAsync(nowhere);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), nowhere);
            Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain("<meta name='robots' content='noindex, nofollow' />")
                .And.Contain($"<title>{Identities.Frodo} | Homebase.id</title>").And.Not.Contain("<main"), nowhere);
        }

        // at an address it has no page for the older layout shows, without the fonts of the site
        Assert.That(TextOf(await visitor.GetStringAsync("/links")), Does.StartWith("<main id=\"page-text\">").And.Not.Contain("Fresh bread"));

        var sitemap = await visitor.GetStringAsync("/sitemap.xml");
        var locations = System.Text.RegularExpressions.Regex.Matches(sitemap, "<loc>([^<]*)</loc>").Select(m => m.Groups[1].Value).ToList();
        Assert.That(locations, Is.EqualTo(new[] { "", "connections", "links", "about", "posts", "services" }.Select(path => $"https://{Identities.Frodo}/{path}")));
    }

    /// <summary>
    /// Of everything there is one for anyone and one for connections: in a homepage that has every list, and at every
    /// address of the older one
    /// </summary>
    [Test]
    public async Task OnlyWhatAnyoneMaySee_IsInIt_WhoeverAsks()
    {
        const string secret = "For friends only";
        var owner = await LoginAsOwner(Identities.Frodo);
        foreach (var (visibleTo, text) in new[]
                 {
                     (AccessControlList.Connected, secret), (AccessControlList.Authenticated, secret), (AccessControlList.OwnerOnly, secret),
                     (AccessControlList.Anonymous, "For anyone")
                 })
        {
            await SaveAsync(BuiltInProfileAttributes.Status, new { status = $"{text}: status" });
            await SaveAsync(BuiltInProfileAttributes.BioSummary, new { short_bio = $"{text}: summary" });
            await SaveAsync(BuiltInProfileAttributes.Bio, new { short_bio = $"{text}: bio" });
            await SaveAsync(BuiltInProfileAttributes.Experience, new { short_bio = $"{text}: experience" });
            await SaveAsync(BuiltInProfileAttributes.Link, new { link_text = $"{text}: link", link_target = "https://x.example" });

            // not encrypted, so that who may see it is all that keeps it back
            Task SaveAsync(Guid type, object data) => UploadAsync(owner, ContactsApp.ProfileDrive, ProfileAttributeService.AttributeFileType,
                OdinSystemSerializer.Serialize(new { type = type.ToString("N"), priority = 1, data }), visibleTo, type);
        }

        // a post for friends in a channel for anyone, a channel for friends on a drive anyone reads, and one on a drive they don't
        var open = await CreateChannelAsync(owner, "For anyone: channel", "open");
        await PostAsync(owner, open, "For anyone: post");
        await PostAsync(owner, open, $"{secret}: post", AccessControlList.Connected);
        var friends = await CreateChannelAsync(owner, $"{secret}: channel", "friends", visibleTo: AccessControlList.Connected);
        await PostAsync(owner, friends, $"{secret}: post in it");
        var closed = await CreateChannelAsync(owner, $"{secret}: drive", "closed", anyoneReads: false);
        await PostAsync(owner, closed, $"{secret}: post on it");

        object[] everything =
        [
            new { kind = "status" }, new { kind = "bio" }, new { kind = "experience" }, new { kind = "links" }, new { kind = "posts" },
            new { kind = "posts", look = "rows" }, new { kind = "channels" }, new { kind = "channels", look = "buttons", include = new[] { "open", "friends", "closed" } }
        ];
        await SaveSettingsAsync(owner, Settings(new { pages = new[] { new { address = "home", blocks = everything } } }));

        using var visitor = Visitor();
        foreach (var path in new[] { "/", "/about", "/links", "/posts", "/connections", "/posts/open" })
        {
            var anyone = TextOf(await visitor.GetStringAsync(path));
            Assert.That(anyone, Does.Not.Contain(secret), path);

            var signedIn = await visitor.SendAsync(SignInHttp.Request(HttpMethod.Get, Identities.Frodo, path, (SignInHttp.OwnerCookie, owner.Token.ToString())));
            Assert.That(TextOf(await signedIn.Content.ReadAsStringAsync()), Is.EqualTo(anyone), path);
            if (path != "/") continue;
            foreach (var what in new[] { "status", "summary", "bio", "experience", "link", "channel", "post" })
            {
                Assert.That(anyone, Does.Contain($"For anyone: {what}"));
            }
        }

        foreach (var path in new[] { "/posts/friends", "/posts/closed" })
        {
            var response = await visitor.GetAsync(path);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), path);
            Assert.That(await response.Content.ReadAsStringAsync(), Does.Not.Contain($"{secret}: post").And.Not.Contain("<main"), path);
        }
    }

    /// <summary>The owner console lists archived drives, to its owner; a page is an anonymous visitor's all the same</summary>
    [Test]
    public async Task AnArchivedChannel_IsNowhere_AlsoWhenTheOwnerWithTheMasterKeyAsks()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSettingsAsync(owner, Settings(Bakery));
        var channel = await CreateChannelAsync(owner, "Old news", "old-news");
        var id = Guid.NewGuid();
        await UploadAsync(owner, channel, PostFileType,
            OdinSystemSerializer.Serialize(new { type = "Tweet", caption = "An archived post", id = id.ToString("N") }), tag: id);
        var master = new CallerContext(owner.Identity, Guid.NewGuid().ToByteArray().ToSensitiveByteArray(), SecurityGroupType.Owner);
        string[] addresses = ["/posts/old-news", $"/posts/{channel.Alias}", $"/posts/old-news/{id:N}", $"/posts/{channel.Alias}/{id:N}"];
        foreach (var address in addresses)
        {
            Assert.That(await PublicPageCall.GetAsync(Host, Identities.Frodo, address, caller: master), Does.Contain("An archived post"), address);
        }

        Assert.That((await owner.Admin.SetArchiveFlag(channel, archived: true)).IsSuccessStatusCode, Is.True);
        await using var scope = Host.GetTenantScope(Identities.Frodo).BeginLifetimeScope();
        var visitor = await scope.Resolve<LinkPreviewAuthenticationService>().GetAnonymousContextAsync();
        Assert.That(visitor.PermissionsContext.HasDrivePermission(channel.Alias, DrivePermission.Read), Is.False);
        foreach (var address in addresses)
        {
            Assert.That(await PublicPageCall.GetAsync(Host, Identities.Frodo, address, status: 404, caller: master), Does.Not.Contain("rchived post"), address);
        }

        Assert.That(await PublicPageCall.GetAsync(Host, Identities.Frodo, "/posts", caller: master), Does.Contain("<main").And.Not.Contain("Old news"));
    }

    [Test]
    public async Task Connections_AreLinks_WhenTheOwnerLetsAnyoneSeeThem_AndNotOneIsOtherwise()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.CreatePeerDriveAsync(owner, sam, DrivePermission.Read, "a drive", allowAnonymousReads: false);
        Assert.That((await owner.Followers.FollowAsync(sam.Identity)).IsSuccessStatusCode, Is.True);
        // with posts on it too, so its text is kept: a switch counts at once all the same
        await SaveSettingsAsync(owner, Settings(new
        {
            pages = new[] { new { address = "home", blocks = new object[] { new { kind = "connections", title = "People" }, new { kind = "posts" }, new { kind = "heading", text = "End" } } } }
        }));
        await PostAsync(owner, await CreateChannelAsync(owner, "Open", "open"), "A post");

        using var visitor = Visitor();
        var link = $"<a href=\"https://{Identities.Sam}/\">{Identities.Sam}</a>";
        foreach (var path in new[] { "/", "/connections" })
        {
            Assert.That(TextOf(await visitor.GetStringAsync(path)), Does.Not.Contain(Identities.Sam).And.Not.Contain("People"), path);
        }

        foreach (var (flag, title, other) in new[]
                 {
                     (TenantConfigFlagNames.AnonymousVisitorsCanViewConnections, "Connections", "Following"),
                     (TenantConfigFlagNames.AnonymousVisitorsCanViewWhoIFollow, "Following", "Connections")
                 })
        {
            await owner.Admin.UpdateTenantSettingsFlag(flag, bool.TrueString);
            Assert.That(await visitor.GetStringAsync("/"), Does.Contain($"<h2>People</h2>\n<h2>{title}</h2>\n<ul><li>{link}</li></ul>"));
            Assert.That(await visitor.GetStringAsync("/connections"), Does.Contain($"<h2>{title}</h2>\n<ul><li>{link}</li></ul>").And.Not.Contain($"<h2>{other}</h2>"));
            Assert.That(await visitor.GetStringAsync("/"), Does.Not.Contain("<img"));
            await owner.Admin.UpdateTenantSettingsFlag(flag, bool.FalseString);
            Assert.That(TextOf(await visitor.GetStringAsync("/")), Does.Not.Contain(Identities.Sam));
        }
    }

    [Test]
    public async Task ADeletedPost_AChangedOne_TheSettingsAndTheProfile_AreRightAtTheNextVisit()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        object[] blocks = [new { kind = "status" }, new { kind = "posts" }];
        var site = await SaveSettingsAsync(owner, Settings(new { pages = new[] { new { address = "home", blocks } } }));
        var channel = await CreateChannelAsync(owner, "News", "news");
        var deleted = await PostAsync(owner, channel, "A post to delete");
        var changed = await PostAsync(owner, channel, "A post with a tpyo");
        using var visitor = Visitor();
        string[] addresses = ["/", "/posts", "/posts/news"];
        foreach (var address in addresses)
        {
            Assert.That(await visitor.GetStringAsync(address), Does.Contain("A post to delete").And.Contain("A post with a tpyo"), address);
        }

        Assert.That((await owner.V1.Drive.SoftDeleteFile(deleted.File)).IsSuccessStatusCode, Is.True);
        Assert.That((await owner.V1.Drive.UpdateExistingMetadata(changed.File, changed.NewVersionTag, PostMetadata("A post without one"))).IsSuccessStatusCode, Is.True);
        foreach (var address in addresses)
        {
            Assert.That(await visitor.GetStringAsync(address),
                Does.Contain("A post without one").And.Not.Contain("A post to delete").And.Not.Contain("tpyo"), address);
        }

        var status = (await owner.V1.Drive.UploadNewMetadata(ContactsApp.ProfileDrive, Status("Out for lunch"))).Content!;
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("<p>Out for lunch</p>"));
        Assert.That((await owner.V1.Drive.UpdateExistingMetadata(status.File, status.NewVersionTag, Status("Back again"))).IsSuccessStatusCode, Is.True);
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("<p>Back again</p>").And.Not.Contain("lunch"));

        await SaveSettingsAsync(owner, Settings(Bakery), site);
        Assert.That(await visitor.GetStringAsync("/"), Does.Contain("Fresh bread"));

        static UploadFileMetadata Status(string text) => Metadata(ProfileAttributeService.AttributeFileType,
            OdinSystemSerializer.Serialize(new { data = new { status = text } }), tag: BuiltInProfileAttributes.Status);
    }

    /// <summary>
    /// The published file and its date are two entries in the store's cache, and another server hears of each on its own: so a
    /// visit may come between them. The text is of the file as it is then, and not for an hour of the one before.
    /// </summary>
    [Test]
    public async Task ThePublishedProfile_IsReadAgainWhenItChanges_WhateverItsDateSays()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await UploadAsync(owner, ContactsApp.ProfileDrive, ProfileAttributeService.AttributeFileType,
            OdinSystemSerializer.Serialize(new { data = new { status = "Before" } }), tag: BuiltInProfileAttributes.Status);
        await SaveSettingsAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts });
        using var visitor = Visitor();
        Assert.That(await visitor.GetStringAsync("/about"), Does.Contain("<p>Before</p>"));

        await using var scope = Host.GetTenantScope(Identities.Frodo).BeginLifetimeScope();
        var (_, _, published) = await scope.Resolve<StaticFileContentService>().GetStaticFileStreamAsync(StaticFileConstants.SiteDataFileName);
        // as StaticFileContentService keeps the file itself, beside its date
        var content = new GuidId(ByteArrayUtil.ReduceSHA256Hash($"{StaticFileConstants.SiteDataFileName}_data"));
        await TenantSystemStorage.CreateSingleKeyValueStorage(Guid.Parse("3609449a-2f7f-4111-b300-3408a920aa2e")).UpsertBytesAsync(
            scope.Resolve<IdentityDatabase>().KeyValueCached, content,
            published.ToStringFromUtf8Bytes().Replace("Before", "After").ToUtf8ByteArray());
        Assert.That(await visitor.GetStringAsync("/about"), Does.Contain("<p>After</p>"));
    }

    /// <summary>
    /// As older versions of the app saved a long one: its text in a payload, and next to nothing in the header. Reading the
    /// payload of one that isn't JSON is an error in the log, which fails a test.
    /// </summary>
    [Test]
    public async Task AnOldPostWithoutTextInItsHeader_IsListedAsThat_WithoutReadingItsPayload()
    {
        const string words = "This old post needs to be updated. Open it to read it.";
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSettingsAsync(owner, Settings(new { pages = new[] { new { address = "home", blocks = new object[]
        {
            new { kind = "posts", title = "News" }, new { kind = "posts", look = "rows" }, new { kind = "channels" }, new { kind = "pictures" }
        } } } }));
        var channel = await CreateChannelAsync(owner, "News", "news");
        await PostAsync(owner, channel, "A post of today");
        var ids = new List<string>();
        foreach (var header in new[] { null, "{}", """{"channelId":"x","type":"Article"}""", "{cut off" })
        {
            var id = Guid.NewGuid();
            ids.Add(id.ToString("N"));
            await OldPostAsync(header, "not json", id);
        }

        foreach (var (header, slug) in new[] { ((string?)null, "long-ago"), ("""{"channelId":"x","type":"Article","abstract":"Of the header"}""", "longer-ago") })
        {
            var id = Guid.NewGuid();
            ids.Add(id.ToString("N"));
            await OldPostAsync(header, OdinSystemSerializer.Serialize(new
            {
                type = "Article", id = id.ToString("N"), slug, caption = $"It was {slug}",
                body = new[] { new { type = "p", children = new[] { new { text = $"The text of {slug}" } } } }
            }), id, slug);
        }

        await OldPostAsync(null, "not json", tag: null);

        using var visitor = Visitor();
        foreach (var address in new[] { "/", "/posts", "/posts/news" })
        {
            var text = TextOf(await visitor.GetStringAsync(address));
            Assert.That(text, Does.Contain("A post of today"), address);
            foreach (var id in ids) Assert.That(text, Does.Contain($"<article><p><a href=\"/posts/news/{id}\">{words}</a></p></article>"), address);
            // the one without an address is left out
            Assert.That(text.Split(words), Has.Length.EqualTo((address == "/" ? 2 : 1) * ids.Count + 1), address);
        }

        var sitemap = await visitor.GetStringAsync("/sitemap.xml");
        foreach (var id in ids) Assert.That(sitemap, Does.Contain($"/posts/news/{id}</loc>"));

        foreach (var slug in new[] { "long-ago", "longer-ago" })
        {
            Assert.That(TextOf(await visitor.GetStringAsync($"/posts/news/{slug}")), Does.Contain($"<h1>It was {slug}</h1>").And.Contain($"<p>The text of {slug}</p>"));
        }

        Assert.That(await visitor.GetStringAsync("/posts/news/longer-ago"), Does.Contain("<p>Of the header</p>"), "what only the header has stays");

        Task OldPostAsync(string? header, string payload, Guid? tag, string? slug = null) => UploadOldPostAsync(owner, channel, header, payload, tag, slug);
    }

    /// <summary>The app draws an old post by the first picture or video it has, so one that starts with a video is no picture</summary>
    [Test]
    public async Task AnOldPost_IsAmongThePictures_WhenItStartsWithOne()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSettingsAsync(owner, Settings(new { pages = new[] { new { address = "home", blocks = new[] { new { kind = "pictures" } } } } }));
        var channel = await CreateChannelAsync(owner, "News", "news");
        var (picture, video) = (Guid.NewGuid(), Guid.NewGuid());
        await UploadAsync(picture, "image/jpeg", "video/mp4");
        await UploadAsync(video, "video/mp4", "image/jpeg");

        using var visitor = Visitor();
        Assert.That(TextOf(await visitor.GetStringAsync("/")), Does.Contain($"/posts/news/{picture:N}").And.Not.Contain($"{video:N}"));

        async Task UploadAsync(Guid id, params string[] types)
        {
            var files = types.Select((type, i) => new TestPayloadDefinition { Key = $"pst_mdi{i}", ContentType = type, Content = [1] })
                .Prepend(new TestPayloadDefinition { Key = "dflt_key", ContentType = "application/json", Content = "{}"u8.ToArray() }).ToList();
            var saved = await owner.V1.Drive.UploadNewFile(channel, Metadata(PostFileType, null, tag: id),
                new UploadManifest { PayloadDescriptors = files.Select(file => file.ToPayloadDescriptor()).ToList() }, files);
            Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
    }

    /// <summary>A reader of the feed has nothing of the page, so there an old article is read; of two that can't be, the rest stays</summary>
    [Test]
    public async Task TheFeed_HasOldArticlesWithTheirText()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSettingsAsync(owner, Settings(Bakery));
        var channel = await CreateChannelAsync(owner, "News", "news");
        foreach (var header in new[] { null, """{"channelId":"x","type":"Article"}""" })
        {
            var id = Guid.NewGuid();
            await UploadOldPostAsync(owner, channel, header, "not json", id);
            await UploadOldPostAsync(owner, channel, header, OdinSystemSerializer.Serialize(new
            {
                type = "Article", id = id.ToString("N"), caption = $"Long ago, {header?.Length ?? 0}", @abstract = "And far away"
            }), id);
        }

        ExpectErrorLogEvent("Failed reading post", count: 2);
        using var visitor = Visitor();
        var feed = await visitor.GetStringAsync("/feed.xml");
        foreach (var title in new[] { "Long ago, 0", "Long ago, 34" }) Assert.That(feed, Does.Contain($"<title>{title}</title>"));
        Assert.That(System.Text.RegularExpressions.Regex.Matches(feed, "<item>"), Has.Count.EqualTo(2), feed);
        Assert.That(System.Text.RegularExpressions.Regex.Matches(feed, "<description>And far away</description>"), Has.Count.EqualTo(2), feed);
    }

    /// <summary>
    /// As the app opens it: what its payloads have goes before what its header has, the default one first. A long caption or
    /// abstract is cut off in the header, and so is a body left out of it.
    /// </summary>
    [Test]
    public async Task APostThatIsOpened_HasAllThatItsPayloadsHave()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSettingsAsync(owner, Settings(Bakery));
        var channel = await CreateChannelAsync(owner, "News", "news");
        const string body = """[{"type":"p","children":[{"text":"Smørrebrød 🥖 & more"}]}]""";
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body.ToUtf8ByteArray())).ToLowerInvariant();
        var bodyDoc = $$"""{"format":"tiptap-v1","slateHash":"{{hash}}","doc":{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"From the document"}]}]} }""";

        foreach (var (slug, header, payloads, texts) in new[]
                 {
                     ("caption", """{"type":"Tweet","slug":"caption","caption":"The start..."}""",
                         new[] { ("pst_text", """{"type":"Tweet","caption":"The start and the end"}""") }, new[] { "<h1>The start and the end</h1>" }),
                     ("abstract", $$"""{"type":"Article","slug":"abstract","caption":"A title","abstract":"The start...","body":{{body}} }""",
                         [("pst_text", """{"type":"Article","abstract":"The start and the end"}""")], ["<p>The start and the end</p>", "<p>Sm&#248;rrebr&#248;d &#129366; &amp; more</p>"]),
                     ("both", """{"type":"Article"}""",
                         [("dflt_key", $$"""{"type":"Article","slug":"both","caption":"A title","abstract":"The start...","body":{{body}} }"""), ("pst_text", """{"type":"Article","abstract":"The start and the end"}""")],
                         ["<h1>A title</h1>", "<p>The start and the end</p>", "<p>Sm&#248;rrebr&#248;d &#129366; &amp; more</p>"]),
                     ("document", """{"type":"Article","slug":"document","caption":"A title"}""",
                         [("pst_text", $$"""{"type":"Article","body":{{body}},"bodyDoc":{{bodyDoc}} }""")], ["<p>From the document</p>"]),
                     ("old-document", """{"type":"Article"}""",
                         [("dflt_key", $$"""{"type":"Article","slug":"old-document","caption":"A title","body":{{body}},"bodyDoc":{{bodyDoc}} }""")], ["<p>From the document</p>"])
                 })
        {
            await UploadOldPostAsync(owner, channel, header, payloads, Guid.NewGuid(), slug);
            using var visitor = Visitor();
            var page = TextOf(await visitor.GetStringAsync($"/posts/news/{slug}"));
            foreach (var text in texts) Assert.That(page, Does.Contain(text), slug);
            Assert.That(page[..page.IndexOf("<nav>", StringComparison.Ordinal)], Does.Not.Contain("..."), slug);
        }
    }

    /// <summary>A long description puts a channel's definition in a payload; that, and one that can't be read, cost no other channel</summary>
    [Test]
    public async Task AChannelWithALongDescription_IsThere_AndOneThatCannotBeRead_LeavesTheRest()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSettingsAsync(owner, Settings(new { pages = new[] { new { address = "home", blocks = new[] { new { kind = "channels" }, new { kind = "posts" } } } } }));
        await PostAsync(owner, await CreateChannelAsync(owner, "News", "news"), "A post of today");

        var wordy = new TargetDrive { Alias = Guid.NewGuid(), Type = SystemDriveConstants.ChannelDriveType };
        await owner.Admin.CreateDrive(wordy, "Wordy", allowAnonymousReads: true);
        var definition = new TestPayloadDefinition
        {
            Key = "dflt_key", ContentType = "application/json",
            Content = OdinSystemSerializer.Serialize(new { name = "Wordy", slug = "wordy", description = string.Concat(Enumerable.Repeat("On and on. ", 900)), showOnHomePage = true }).ToUtf8ByteArray()
        };
        var saved = await owner.V1.Drive.UploadNewFile(wordy, Metadata(ChannelDefinitionFileType, null),
            new UploadManifest { PayloadDescriptors = [definition.ToPayloadDescriptor()] }, [definition]);
        Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await UploadOldPostAsync(owner, wordy, """{"type":"Article","slug":"first","caption":"The first"}""", [], null, "first");

        using var visitor = Visitor();
        await CheckAsync();
        Assert.That(TextOf(await visitor.GetStringAsync("/posts/wordy/first")), Does.Contain("<h1>The first</h1>").And.Contain("<a href=\"/posts/wordy\">Wordy</a>"));

        var broken = new TargetDrive { Alias = Guid.NewGuid(), Type = SystemDriveConstants.ChannelDriveType };
        await owner.Admin.CreateDrive(broken, "Broken", allowAnonymousReads: true);
        await UploadAsync(owner, broken, ChannelDefinitionFileType, "not json");
        await UploadOldPostAsync(owner, broken, """{"type":"Article","slug":"second","caption":"The second"}""", [], null, "second");
        // one for each address that looks for all channels, and one for the post in it
        ExpectErrorLogEvent("Failed reading the definition of channel", count: 8);
        await CheckAsync();
        Assert.That(TextOf(await visitor.GetStringAsync($"/posts/{broken.Alias}/second")), Does.Contain("<h1>The second</h1>"));
        // either may be of the one that can't be read, or of none
        foreach (var address in new[] { "/posts/broken", "/posts/anything/at-all" })
        {
            Assert.That(await visitor.GetStringAsync(address), Does.Contain("<title>").And.Not.Contain("name='robots'").And.Not.Contain("<main"), address);
        }

        async Task CheckAsync()
        {
            foreach (var address in new[] { "/", "/posts" })
            {
                Assert.That(TextOf(await visitor.GetStringAsync(address)), Does.Contain("A post of today").And.Contain("The first"), address);
            }

            Assert.That(TextOf(await visitor.GetStringAsync("/posts/wordy")), Does.Contain("<h1>Wordy</h1>\n<p>On and on. ").And.Contain("The first"));
            Assert.That(await visitor.GetStringAsync("/sitemap.xml"), Does.Contain("/posts/news</loc>").And.Contain("/posts/wordy/first</loc>"));
            Assert.That(await visitor.GetStringAsync("/feed.xml"), Does.Contain("<title>The first</title>"));
        }
    }

    [Test]
    public async Task AtMost500Connections_AndAsManyTheOwnerFollows_AreInIt()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSettingsAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts });
        await using var scope = Host.GetTenantScope(Identities.Frodo).BeginLifetimeScope();
        var database = scope.Resolve<IdentityDatabase>();
        for (var i = 0; i < 510; i++)
        {
            await database.ConnectionsCached.InsertAsync(new ConnectionsRecord
            {
                identity = (OdinId)$"c{i}.example", displayName = "", status = (int)ConnectionStatus.Connected, data = []
            });
            await database.ImFollowingCached.InsertAsync(new ImFollowingRecord { identity = (OdinId)$"f{i}.example", driveId = Guid.Empty });
        }

        await owner.Admin.UpdateTenantSettingsFlag(TenantConfigFlagNames.AnonymousVisitorsCanViewConnections, bool.TrueString);
        await owner.Admin.UpdateTenantSettingsFlag(TenantConfigFlagNames.AnonymousVisitorsCanViewWhoIFollow, bool.TrueString);
        using var visitor = Visitor();
        var page = TextOf(await visitor.GetStringAsync("/connections"));
        foreach (var kind in new[] { "c", "f" })
        {
            Assert.That(System.Text.RegularExpressions.Regex.Matches(page, $"https://{kind}[0-9]+\\.example"), Has.Count.EqualTo(500), kind);
        }

        // the app shows the first page of them, and goes on from there
        var data = PageDataPageTests.DataIn(await visitor.GetStringAsync("/connections"));
        Assert.That(data["connections"]!["results"]!.AsArray(), Has.Count.EqualTo(30));
        var asked = System.Text.Json.Nodes.JsonNode.Parse(await visitor.GetStringAsync("/api/v2/followers/identities-i-follow?count=30"))!;
        Assert.That(data["following"]!["cursor"]!.GetValue<string>(), Is.EqualTo(asked["cursor"]!.GetValue<string>()));
        Assert.That(data["following"]!["results"]!.AsArray().Select(f => f!["odinId"]!.GetValue<string>()),
            Is.EqualTo(asked["results"]!.AsArray().Select(f => f!["odinId"]!.GetValue<string>())));
    }

    /// <summary>Then any address may be a page of the owner's site, which a noindex would take out of a search engine</summary>
    [Test]
    public async Task WithoutTheSettings_AnUnknownAddress_HasNoRobotsTag()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var theme = await SaveSettingsAsync(owner, Settings(Bakery));
        using var visitor = Visitor();
        Assert.That(await (await visitor.GetAsync("/nowhere")).Content.ReadAsStringAsync(), Does.Contain("<meta name='robots' content='noindex, nofollow' />"));

        await PublicSiteTheme.SetRawAsync(owner, "{ not json", theme);
        Assert.That(await visitor.GetStringAsync("/services"), Does.Contain("<title>").And.Not.Contain("name='robots'"));
        Assert.That(await visitor.GetStringAsync("/about"), Does.Contain("<meta name='robots' content='index, follow' />"));
    }

    [TestCase("about")]
    [TestCase("start")]
    public async Task TheHomePageOfASite_IsAtTheRoot_AlsoWhenItIsAskedForByItsAddress(string address)
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSettingsAsync(owner, Settings(new { home = address, pages = new[] { new { address = "services", title = "Services" }, new { address, title = "Me" } } }));
        using var visitor = Visitor();
        foreach (var (path, canonical) in new[] { ("/", "/"), ($"/{address}", "/"), ("/services", "/services"), ("/links", "/links") })
        {
            AssertCanonical(await visitor.GetStringAsync(path), canonical);
        }

        var sitemap = await visitor.GetStringAsync("/sitemap.xml");
        Assert.That(sitemap, Does.Contain($"<loc>https://{Identities.Frodo}/</loc>").And.Contain("/services</loc>").And.Contain("/links</loc>").And.Not.Contain($"/{address}</loc>"));
    }

    [Test]
    public async Task APost_HasOneAddress_HoweverItIsAskedFor()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSettingsAsync(owner, Settings(Bakery));
        var channel = await CreateChannelAsync(owner, "News", "news");
        var id = Guid.NewGuid();
        await UploadOldPostAsync(owner, channel, $$"""{"type":"Article","id":"{{id:N}}","slug":"rugbrød & more","caption":"Rye"}""", [], id, "rugbrød & more");
        var unnamed = Guid.NewGuid();
        await UploadOldPostAsync(owner, channel, $$"""{"type":"Tweet","id":"{{unnamed:N}}","slug":"{{unnamed:N}}","caption":"No name"}""", [], unnamed, $"{unnamed:N}");

        using var visitor = Visitor();
        var sitemap = await visitor.GetStringAsync("/sitemap.xml");
        foreach (var (key, own) in new[] { ("rugbr%C3%B8d%20%26%20more", "rugbr%C3%B8d%20%26%20more"), ($"{id:N}", "rugbr%C3%B8d%20%26%20more"), ($"{unnamed:D}", $"{unnamed:N}") })
        {
            foreach (var channelKey in new[] { "news", "NEWS", $"{channel.Alias}" })
            {
                var page = await visitor.GetStringAsync($"/posts/{channelKey}/{key}");
                AssertCanonical(page, $"/posts/news/{own}");
                AssertCanonical(await visitor.GetStringAsync($"/posts/{channelKey}/{key}/0"), $"/posts/news/{own}/0");
            }

            Assert.That(sitemap, Does.Contain($"<loc>https://{Identities.Frodo}/posts/news/{own}</loc>"));
        }
    }

    private static void AssertCanonical(string page, string path)
    {
        Assert.That(page, Does.Contain($"<link rel='canonical' href='https://{Identities.Frodo}{path}' />"));
        Assert.That(page, Does.Contain($"<meta property='og:url' content='https://{Identities.Frodo}{path}'/>"));
        Assert.That(page, Does.Contain("<meta name='robots' content='index, follow' />"));
    }

    private static Task UploadOldPostAsync(OwnerSession owner, TargetDrive channel, string? header, string payload, Guid? tag, string? slug = null) =>
        UploadOldPostAsync(owner, channel, header, [("dflt_key", payload)], tag, slug);

    private static async Task UploadOldPostAsync(OwnerSession owner, TargetDrive channel, string? header, (string Key, string Json)[] payloads,
        Guid? tag, string? slug)
    {
        var files = payloads.Select(payload => new TestPayloadDefinition
        {
            Key = payload.Key, ContentType = "application/json", Content = payload.Json.ToUtf8ByteArray()
        }).ToList();
        var metadata = Metadata(PostFileType, header, tag: tag);
        metadata.AppData.DataType = 300;
        // as js-lib's toGuidId, by which a post is found at its slug
        if (slug != null) metadata.AppData.UniqueId = new Guid(Convert.ToHexString(System.Security.Cryptography.MD5.HashData(slug.ToUtf8ByteArray())));
        var saved = await owner.V1.Drive.UploadNewFile(channel, metadata,
            new UploadManifest { PayloadDescriptors = files.Select(file => file.ToPayloadDescriptor()).ToList() }, files);
        Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    /// <summary>It costs the page nothing else, not its own channel's other posts either</summary>
    [Test]
    public async Task APostThatCannotBeRead_LeavesTheRest()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSettingsAsync(owner, Settings(Bakery));
        await PostAsync(owner, await CreateChannelAsync(owner, "News", "news"), "A good post");
        var broken = await CreateChannelAsync(owner, "Broken", "broken");
        await PostAsync(owner, broken, "An older one");
        await UploadAsync(owner, broken, PostFileType, "not json");
        await PostAsync(owner, broken, "A newer one");
        ExpectErrorLogEvent("Failed deserializing post content from header", count: 2);
        ExpectErrorLogEvent("Failed reading post", count: 3);

        using var visitor = Visitor();
        Assert.That(System.Text.RegularExpressions.Regex.Matches(await visitor.GetStringAsync("/sitemap.xml"), "<loc>[^<]*/posts/(news|broken)/[^<]+</loc>"), Has.Count.EqualTo(3));
        Assert.That(await visitor.GetStringAsync("/"),
            Does.Contain("<h1>Fresh bread &amp; cake</h1>").And.Contain("A good post").And.Contain("An older one").And.Contain("A newer one"));
        Assert.That(await visitor.GetStringAsync("/posts/broken"), Does.Contain("An older one").And.Contain("A newer one"));
    }

    [TestCase("/ssr", "/")]
    [TestCase("/ssr/home", "/")]
    [TestCase("/ssr/about", "/about")]
    [TestCase("/ssr/posts/x/y", "/posts/x/y")]
    [TestCase("/ssr//evil.example/", "/evil.example")]
    public async Task AnOldSsrAddress_RedirectsForGood(string old, string now)
    {
        using var visitor = Visitor();
        var response = await visitor.GetAsync(new Uri($"https://{Identities.Frodo}{old}"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MovedPermanently));
        Assert.That(response.Headers.Location!.OriginalString, Is.EqualTo(now));
    }

    //

    private static string TextOf(string html)
    {
        var start = html.IndexOf("<main", StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), html);
        return html[start..html.IndexOf("</main>", StringComparison.Ordinal)].ReplaceLineEndings("\n");
    }

    internal static Task<UploadResult> SaveSettingsAsync(OwnerSession owner, object settings, UploadResult? theme = null) =>
        PublicSiteTheme.SetRawAsync(owner, OdinSystemSerializer.Serialize(new { data = settings }), theme);

    internal static async Task<TargetDrive> CreateChannelAsync(OwnerSession owner, string name, string slug, bool anyoneReads = true,
        AccessControlList? visibleTo = null)
    {
        var drive = new TargetDrive { Alias = Guid.NewGuid(), Type = SystemDriveConstants.ChannelDriveType };
        await owner.Admin.CreateDrive(drive, name, allowAnonymousReads: anyoneReads);
        var metadata = Metadata(ChannelDefinitionFileType, OdinSystemSerializer.Serialize(new { name, slug, description = "", showOnHomePage = true }), visibleTo);
        metadata.AppData.UniqueId = drive.Alias;
        Assert.That((await owner.V1.Drive.UploadNewMetadata(drive, metadata)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return drive;
    }

    internal static async Task<UploadResult> PostAsync(OwnerSession owner, TargetDrive channel, string caption, AccessControlList? visibleTo = null)
    {
        var response = await owner.V1.Drive.UploadNewMetadata(channel, PostMetadata(caption, visibleTo));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return response.Content!;
    }

    private static UploadFileMetadata PostMetadata(string caption, AccessControlList? visibleTo = null)
    {
        var id = Guid.NewGuid().ToString("N");
        return Metadata(PostFileType, OdinSystemSerializer.Serialize(new { type = "Tweet", caption, id, slug = id }), visibleTo);
    }

    private static async Task UploadAsync(OwnerSession owner, TargetDrive drive, int fileType, string content, AccessControlList? visibleTo = null,
        Guid? tag = null)
    {
        var response = await owner.V1.Drive.UploadNewMetadata(drive, Metadata(fileType, content, visibleTo, tag));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    internal static UploadFileMetadata Metadata(int fileType, string? content, AccessControlList? visibleTo = null, Guid? tag = null) => new()
    {
        AllowDistribution = false,
        IsEncrypted = false,
        AppData = new()
        {
            FileType = fileType,
            Content = content,
            UniqueId = Guid.NewGuid(),
            Tags = tag == null ? null : [tag.Value],
            UserDate = fileType == PostFileType ? UnixTimeUtc.Now() : null
        },
        AccessControlList = visibleTo ?? AccessControlList.Anonymous
    };
}
