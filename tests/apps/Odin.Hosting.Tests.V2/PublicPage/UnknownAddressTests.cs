#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Odin.Core.Serialization;
using Odin.Hosting.Controllers.Home.Service;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.YouAuth;
using Odin.Services.Admin.Tenants;
using Odin.Services.Contacts;
using Odin.Services.Optimization.Cdn;
using Odin.Services.PublicPage;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// An address the website doesn't have is a 404 (#2445): with the browser app for a page, which shows its own "not found",
/// and with nothing for a file, which a program would take the page for
/// </summary>
[TestFixture]
public class UnknownAddressTests : PublicPageFixture
{
    private static readonly object Site = new
    {
        pages = new object[] { new { address = "start", title = "Start" }, new { address = "services", title = "Services" } }
    };

    private static readonly string[] AppAddresses =
    [
        "/", "/about", "/links", "/posts", "/connections", "/home-preview", "/preview?a=b", "/card?host=app", "/linked",
        "/action?targetPath=%2Fowner", "/ping", "/authorization-code-callback?identity=sam.dotyou.cloud", "/HOME-PREVIEW", "/ping/",
        $"/?youauth-logon={Identities.Sam}", $"/about?youauth-logon={Identities.Sam}"
    ];

    [Test]
    public async Task ThePagesOfASite_AndTheAddressesOfTheApp_AreThere_SignedInAndNot()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSiteAsync(owner);
        using var visitor = Visitor();
        foreach (var address in (string[]) [.. AppAddresses, "/start", "/services", "/SERVICES", "/services/"])
        {
            await AssertAppAsync(await visitor.GetAsync(address), address);
            await AssertAppAsync(await visitor.SendAsync(
                SignInHttp.Request(HttpMethod.Get, Identities.Frodo, address, (SignInHttp.OwnerCookie, owner.Token.ToString()))), $"{address}, signed in");
        }
    }

    [Test]
    public async Task APageNobodyHas_Is404_WithTheApp()
    {
        await SaveSiteAsync(await LoginAsOwner(Identities.Frodo));
        using var visitor = Visitor();
        foreach (var address in new[]
                 {
                     "/nothing-here", "/owner-of-it", "/services/more", "/about/more", "/ping/pong", "/preview/more",
                     "/posts/news/a-post/0/more", "/api", "/nothing.txt/more"
                 })
        {
            var page = await AssertAppAsync(await visitor.GetAsync(address), address, HttpStatusCode.NotFound);
            Assert.That(page, Does.Contain("<meta name='robots' content='noindex, nofollow' />")
                .And.Contain($"<title>{Identities.Frodo} | Homebase.id</title>").And.Not.Contain("<main"), address);
        }
    }

    [Test]
    public async Task AFileThatIsNotThere_Is404_WithoutAPage()
    {
        await SaveSiteAsync(await LoginAsOwner(Identities.Frodo));
        using var visitor = Visitor();
        foreach (var address in new[]
                 {
                     "/nothing.txt", "/NOTHING.TXT?a=b", "/assets/index-0ld8a5h.js", "/.well-known/ai-catalog.json",
                     "/.well-known/ard.json", "/.well-known/nothing", "/posts/news/a-post/0/nothing.txt"
                 })
        {
            await AssertNothingAsync(visitor, address);
        }
    }

    [Test]
    public async Task WhatTheServerItselfHas_IsThere()
    {
        await SaveSiteAsync(await LoginAsOwner(Identities.Frodo));
        using var visitor = Visitor();
        foreach (var address in new[] { "/index.html", "/robots.txt", "/sitemap.xml", "/feed.xml", "/llms.txt", "/.well-known/did.json", "/.well-known/webfinger" })
        {
            Assert.That((await visitor.GetAsync(address)).StatusCode, Is.EqualTo(HttpStatusCode.OK), address);
        }

        Assert.That(await visitor.GetStringAsync("/.well-known/acme-challenge/ping"), Is.EqualTo("pong"));
    }

    /// <summary>It tells an AI what the website is, as a sentence in the page's data does (#2452)</summary>
    [Test]
    public async Task LlmsTxt_IsOfThisIdentity_AndAnyoneCanOpenWhatItNames()
    {
        await SaveSiteAsync(await LoginAsOwner(Identities.Frodo));
        using var visitor = Visitor();
        await AssertLlmsTxtAsync(visitor, Identities.Frodo, links: 5);

        await Host.GetTenantScope(Identities.Frodo).Resolve<StaticFileContentService>().PublishProfileCardAsync("""{"name":"Frodo Baggins"}""");
        await AssertLlmsTxtAsync(visitor, "Frodo Baggins", links: 6);

        Assert.That(await visitor.GetStringAsync("/"),
            Does.Contain($"\"disambiguatingDescription\":\"The domain {Identities.Frodo} is a Homebase.id identity:"));
    }

    [Test]
    public async Task AskedForTheHeadersOnly_ItIsTheSame()
    {
        await SaveSiteAsync(await LoginAsOwner(Identities.Frodo));
        using var visitor = Visitor();
        foreach (var (address, status) in new[]
                 {
                     ("/", HttpStatusCode.OK), ("/services", HttpStatusCode.OK), ("/ping", HttpStatusCode.OK),
                     ("/nothing-here", HttpStatusCode.NotFound), ("/nothing.txt", HttpStatusCode.NotFound), ("/posts/nothing", HttpStatusCode.NotFound)
                 })
        {
            var response = await visitor.SendAsync(new HttpRequestMessage(HttpMethod.Head, address));
            Assert.That(response.StatusCode, Is.EqualTo(status), address);
            Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo(address == "/nothing.txt" ? null : "text/html"), address);
        }

        var llmsTxt = await visitor.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/llms.txt"));
        Assert.That((llmsTxt.StatusCode, llmsTxt.Content.Headers.ContentType?.MediaType), Is.EqualTo((HttpStatusCode.OK, "text/plain")));
    }

    /// <summary>A name there can be anything, so a dot in it doesn't make a file of it</summary>
    [Test]
    public async Task AChannelAndAPost_WithADotInTheirNames_AreThere()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSiteAsync(owner);
        var channel = await PageTextPageTests.CreateChannelAsync(owner, "Releases", "release.notes");
        var metadata = PageTextPageTests.Metadata(HomeCachingService.PostFileType, OdinSystemSerializer.Serialize(
            new { type = "Article", caption = "What is new", id = Guid.NewGuid().ToString("N"), slug = "version-1.2" }));
        // by which a post is found at its slug
        metadata.AppData.UniqueId = ContactGuid.ToGuidId("version-1.2");
        Assert.That((await owner.V1.Drive.UploadNewMetadata(channel, metadata)).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        using var visitor = Visitor();
        foreach (var address in new[] { "/posts/release.notes", "/posts/release.notes/version-1.2", "/posts/release.notes/version-1.2/pic.jpg" })
        {
            Assert.That(await AssertAppAsync(await visitor.GetAsync(address), address), Does.Contain("What is new"), address);
        }

        foreach (var address in new[] { "/posts/other.notes", "/posts/release.notes/version-1.3", "/posts/release.notes/version-1.2/0/more" })
        {
            var page = await AssertAppAsync(await visitor.GetAsync(address), address, HttpStatusCode.NotFound);
            Assert.That(page, Does.Not.Contain("What is new"), address);
        }
    }

    /// <summary>Any name may then be one of the site's pages, but none of those has a dot</summary>
    [Test]
    public async Task WhileTheSettingsCannotBeRead_APageIsNever404()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await PublicSiteTheme.SetRawAsync(owner, "{ not json");
        using var visitor = Visitor();
        foreach (var address in new[] { "/", "/services", "/nothing-here", "/ping" })
        {
            await AssertAppAsync(await visitor.GetAsync(address), address);
        }

        await AssertNothingAsync(visitor, "/nothing.txt");
    }

    /// <summary>There a page of the site, a channel or a post answers the same whether there is one or not</summary>
    [Test]
    public async Task WhenTheSiteIsDisabled_TheAppHasItsAddressesStill()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await PageTextPageTests.CreateChannelAsync(owner, "News", "news");
        await PageTextPageTests.SaveSettingsAsync(owner, new { themeId = PublicSiteTheme.Disabled, site = Site });
        using var visitor = Visitor();
        foreach (var address in (string[]) [.. AppAddresses, "/posts/news", "/posts/nothing"])
        {
            await AssertAppAsync(await visitor.GetAsync(address), address);
        }

        foreach (var address in new[] { "/services", "/nothing-here" })
        {
            await AssertAppAsync(await visitor.GetAsync(address), address, HttpStatusCode.NotFound);
        }

        await AssertNothingAsync(visitor, "/nothing.txt");
    }

    [Test]
    public async Task WithoutAPublicSite_ItIsTheSame_WithTheNoticeForAPage()
    {
        await SaveSiteAsync(await LoginAsOwner(Identities.Frodo));
        using var visitor = Visitor();
        var admin = Host.Server.Services.GetRequiredService<ITenantAdmin>();
        await admin.DisablePublicWebPresence(Identities.Frodo);
        try
        {
            foreach (var (address, status) in new[]
                     {
                         ("/", HttpStatusCode.OK), ("/about", HttpStatusCode.OK), ("/posts/news", HttpStatusCode.OK),
                         ("/services", HttpStatusCode.NotFound), ("/nothing-here", HttpStatusCode.NotFound)
                     })
            {
                var response = await visitor.GetAsync(address);
                Assert.That(response.StatusCode, Is.EqualTo(status), address);
                Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(HomebasePublicPageService.NoWebPresenceHtml), address);
            }

            await AssertNothingAsync(visitor, "/nothing.txt");
        }
        finally
        {
            await admin.EnablePublicWebPresence(Identities.Frodo);
        }
    }

    private static Task SaveSiteAsync(OwnerSession owner) =>
        PageTextPageTests.SaveSettingsAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts, site = Site });

    private static async Task<string> AssertAppAsync(HttpResponseMessage response, string address, HttpStatusCode status = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(status), $"{address}: {body}");
        Assert.That(body, Does.Contain(Shell), address);
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/html"), address);
        return body;
    }

    private static async Task AssertLlmsTxtAsync(HttpClient visitor, string title, int links)
    {
        var response = await visitor.GetAsync("/llms.txt");
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo("text/plain; charset=utf-8"));
        Assert.That(text, Does.StartWith($"# {title}\n\n> The website of {Identities.Frodo}, a Homebase.id identity:"));

        var addresses = Regex.Matches(text, @"\]\(([^)]*)\)").Select(link => link.Groups[1].Value).ToList();
        Assert.That(addresses, Has.Count.EqualTo(links), text);
        foreach (var link in addresses)
        {
            Assert.That(link, Does.StartWith($"https://{Identities.Frodo}/"));
            Assert.That((await visitor.GetAsync(link)).StatusCode, Is.EqualTo(HttpStatusCode.OK), link);
        }
    }

    /// <summary>To a browser too, which asks for a page</summary>
    private static async Task AssertNothingAsync(HttpClient visitor, string address)
    {
        foreach (var accept in new[] { "*/*", "text/html,application/xhtml+xml" })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Add("Accept", accept);
            var response = await visitor.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), $"{address}: {body}");
            Assert.That(body, Is.Empty, address);
            Assert.That(response.Content.Headers.ContentType, Is.Null, address);
            Assert.That(response.Headers.CacheControl?.ToString(), Is.EqualTo("no-cache"), $"{address}: the next version may have it");
        }
    }
}
