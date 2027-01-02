#nullable enable
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Optimization.Cdn;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>/llms.txt, and the sentence in the page's data, tell an AI what the website is (#2452)</summary>
[TestFixture]
public class LlmsTxtTests : PublicPageFixture
{
    [Test]
    public async Task ItIsOfThisIdentity_AndAnyoneCanOpenWhatItNames()
    {
        await PublicSiteTheme.SetAsync(await LoginAsOwner(Identities.Frodo), PublicSiteTheme.VerticalPosts);
        using var visitor = Visitor();
        await AssertAsync(visitor, Identities.Frodo, links: 5);

        await Host.GetTenantScope(Identities.Frodo).Resolve<StaticFileContentService>().PublishProfileCardAsync("""{"name":"Frodo Baggins"}""");
        await AssertAsync(visitor, "Frodo Baggins", links: 6);

        Assert.That(await visitor.GetStringAsync("/"),
            Does.Contain($"\"disambiguatingDescription\":\"The domain {Identities.Frodo} is a Homebase.id identity:"));
    }

    private static async Task AssertAsync(HttpClient visitor, string title, int links)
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
}
