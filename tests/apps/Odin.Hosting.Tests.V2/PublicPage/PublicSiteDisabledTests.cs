using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Tests.V2.Api;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// "Disable public site" (#2288): with the plan allowing a public web presence, a home whose owner disabled the
/// site (themeId '0'), or that has no theme at all, has nothing of the profile in what the server makes. The browser app
/// is served still, and shows a placeholder by the same rule (odin-js public-app App.tsx).
/// </summary>
[TestFixture]
public class PublicSiteDisabledTests : PublicPageFixture
{
    private static readonly string[] Pages = ["/", "/about", "/links"];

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
            AssertHasNothing(await BodyOf(client, page, HttpStatusCode.OK), page);
        }

        await BodyOf(client, "/sitemap.xml", HttpStatusCode.NotFound);
        await BodyOf(client, "/feed.xml", HttpStatusCode.NotFound);
        Assert.That(await BodyOf(client, "/llms.txt", HttpStatusCode.NotFound), Is.Empty);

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
        var body = await BodyOf(client, "/", HttpStatusCode.OK);
        Assert.That(body.Contains("application/ld+json"), Is.EqualTo(!disabled), body);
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
            Assert.That(body, Does.Contain("<main id=\"page-text\">"), $"GET {page}");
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
        Assert.That(await BodyOf(client, "/", HttpStatusCode.OK), Does.Contain("application/ld+json"));

        // the owner console saves the same theme file with themeId '0'
        var updated = await owner.V1.Drive.UpdateExistingMetadata(theme.File, theme.NewVersionTag,
            PublicSiteTheme.Metadata(PublicSiteTheme.Disabled));
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        AssertHasNothing(await BodyOf(client, "/", HttpStatusCode.OK), "/");
    }

    private static void AssertHasNothing(string body, string path)
    {
        Assert.That(body, Does.Contain(Shell).And.Contain("<meta name='robots' content='noindex, nofollow'/>"), $"GET {path}");
        Assert.That(body, Does.Not.Contain("<main").And.Not.Contain("application/ld+json"), $"GET {path}");
    }

    private static async Task<string> BodyOf(HttpClient client, string path, HttpStatusCode expected)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(expected), $"GET {path}: {body}");
        return body;
    }
}
