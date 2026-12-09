using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.PublicPage;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// "Disable public site" (#2288): with the plan allowing a public web presence, a home whose owner disabled the
/// site (themeId '0'), or that has no theme at all, gets the same server-made output as a plan without one. The
/// browser app already follows that rule (odin-js public-app App.tsx).
/// </summary>
[TestFixture]
public class PublicSiteDisabledTests : V2Fixture
{
    // The index ("/") is proxied to the dev server in the test host; it takes the same PublicSiteSwitch check
    private static readonly string[] Pages = ["/ssr/home", "/ssr/about", "/ssr/links"];

    [TestCase(PublicSiteTheme.Disabled)]
    [TestCase(null)]
    public async Task ADisabledSiteServesNoPublicContent(string themeId)
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        if (themeId != null)
        {
            await PublicSiteTheme.SetAsync(owner, themeId);
        }

        using var client = Host.CreateAnonymousClient(Identities.Frodo);

        foreach (var page in Pages)
        {
            var body = await BodyOf(client, page, HttpStatusCode.OK);
            Assert.That(body, Is.EqualTo(HomebasePublicPageService.NoWebPresenceHtml), $"GET {page}");
        }

        await BodyOf(client, "/sitemap.xml", HttpStatusCode.NotFound);
        await BodyOf(client, "/feed.xml", HttpStatusCode.NotFound);

        var robots = await BodyOf(client, "/robots.txt", HttpStatusCode.OK);
        Assert.That(robots, Does.Contain("Disallow: /"));
        Assert.That(robots, Does.Not.Contain("Sitemap:"));
    }

    // what the browser takes as false (odin-js `!themeId`) is disabled; a theme that isn't an object has no themeId
    [TestCase("""{"type":"x","data":{"themeId":false}}""", true)]
    [TestCase("""{"type":"x","data":{"themeId":0}}""", true)]
    [TestCase("""{"type":"x","data":{"themeId":""}}""", true)]
    [TestCase("""{"type":"x","data":{}}""", true)]
    [TestCase("null", true)]
    [TestCase("""{"type":"x","priority":1.5,"data":{"themeId":"222"}}""", false)]
    public async Task TheThemeIdIsReadAsTheBrowserReadsIt(string content, bool disabled)
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await PublicSiteTheme.SetRawAsync(owner, content);

        using var client = Host.CreateAnonymousClient(Identities.Frodo);
        var body = await BodyOf(client, "/ssr/home", HttpStatusCode.OK);
        Assert.That(body == HomebasePublicPageService.NoWebPresenceHtml, Is.EqualTo(disabled), body);
    }

    [Test]
    public async Task AnEnabledSiteIsUnchanged()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await PublicSiteTheme.SetAsync(owner, PublicSiteTheme.VerticalPosts);

        using var client = Host.CreateAnonymousClient(Identities.Frodo);

        foreach (var page in Pages)
        {
            var body = await BodyOf(client, page, HttpStatusCode.OK);
            Assert.That(body, Does.Not.Contain("This is a Homebase ID."), $"GET {page}");
            Assert.That(body, Does.Contain("application/ld+json"), $"GET {page}");
        }

        await BodyOf(client, "/sitemap.xml", HttpStatusCode.OK);
        await BodyOf(client, "/feed.xml", HttpStatusCode.OK);
        Assert.That(await BodyOf(client, "/robots.txt", HttpStatusCode.OK), Does.Contain("Sitemap:"));
    }

    [Test]
    public async Task DisablingAnEnabledSiteTakesItDown()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var theme = await PublicSiteTheme.SetAsync(owner, PublicSiteTheme.VerticalPosts);
        using var client = Host.CreateAnonymousClient(Identities.Frodo);
        Assert.That(await BodyOf(client, "/ssr/home", HttpStatusCode.OK), Does.Not.Contain("This is a Homebase ID."));

        // the owner console saves the same theme file with themeId '0'
        var updated = await owner.V1.Drive.UpdateExistingMetadata(theme.File, theme.NewVersionTag,
            PublicSiteTheme.Metadata(PublicSiteTheme.Disabled));
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        Assert.That(await BodyOf(client, "/ssr/home", HttpStatusCode.OK), Is.EqualTo(HomebasePublicPageService.NoWebPresenceHtml));
    }

    private static async Task<string> BodyOf(HttpClient client, string path, HttpStatusCode expected)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(expected), $"GET {path}: {body}");
        return body;
    }
}
