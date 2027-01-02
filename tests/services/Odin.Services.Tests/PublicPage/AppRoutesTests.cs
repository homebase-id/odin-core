#nullable enable
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using NUnit.Framework;
using Odin.Services.PublicPage;
using Odin.Services.PublicPage.Sites;

namespace Odin.Services.Tests.PublicPage;

/// <summary>
/// The list of the browser app's addresses (#2445). The same fixture is in odin-js (public-app src/app/__fixtures__), where
/// a test finds its routes in App.tsx and asks the app's router about each address: one that changes is changed in both.
/// </summary>
public class AppRoutesTests
{
    private static readonly JsonNode Fixture = JsonNode.Parse(
        File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "PublicPage", "Fixtures", "app-routes.json")))!;

    [Test]
    public void TheyAreTheRoutesOfTheApp() =>
        Assert.That(AppRoutes.All, Is.EquivalentTo(Fixture["routes"]!.AsArray().Select(route => route!.GetValue<string>())));

    [Test]
    public void AnAddress_IsOneOfThem_WhenTheAppsRouterSaysSo()
    {
        foreach (var (address, isRoute) in Fixture["addresses"]!.AsObject())
        {
            Assert.That(AppRoutes.Has(address), Is.EqualTo(isRoute!.GetValue<bool>()), address);
        }
    }

    [TestCase("/nothing.txt", true)]
    [TestCase("/nothing.txt/", true)]
    [TestCase("/some/more/nothing.json", true)]
    [TestCase("/.env", true)]
    [TestCase("/.well-known", true)]
    [TestCase("/.well-known/nothing", true)]
    [TestCase("/.Well-Known/nothing", true)]
    [TestCase("/posts/a/b/c/d.txt", true)]
    [TestCase("/posts.txt", true)]
    [TestCase("/", false)]
    [TestCase("/nothing-here", false)]
    [TestCase("/nothing.", false)]
    [TestCase("/nothing.txt/more", false)]
    [TestCase("/posts/release.notes", false)]
    [TestCase("/posts/release.notes/version-1.2", false)]
    [TestCase("/posts/release.notes/version-1.2/pic.jpg", false)]
    public void AFile_HasAnExtension_OrIsUnderWellKnown_ButIsNoChannelOrPost(string address, bool isFile) =>
        Assert.That(AppRoutes.IsFile(address), Is.EqualTo(isFile));

    /// <summary>As odin-js (public-app src/site/siteFormat.ts) has them: with another list a page is at one of the two only</summary>
    [Test]
    public void ThePageNamesAnOwnerCannotUse() => Assert.That(SiteReader.Reserved, Is.EquivalentTo(new[]
    {
        "action", "api", "apps", "assets", "authorization-code-callback", "capi", "card", "cards", "cdn", "config", "emoji",
        "ffmpeg-wasm", "fonts", "healthz", "home-preview", "homepage-templates", "icons", "linked", "owner", "ping", "preview",
        "pub", "ssr", "swagger", "test-shutdown"
    }));
}
