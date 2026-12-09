using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Contacts;
using Odin.Services.Profile;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// The server-made About page (#2287) shows the owner's public About section: short bio, bio and
/// Experience entries, including an Experience entry saved without a link or image.
/// </summary>
[TestFixture]
public class HomebaseAboutPageTests : V2Fixture
{
    [Test]
    public async Task AboutPageShowsThePublicAboutSection()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var profile = new V2ProfileClient(owner.Identity, owner.Factory);

        await SetAnonymousAttribute(profile, BuiltInProfileAttributes.BioSummary, new() { ["short_bio"] = "Ring-bearer of the Shire" });
        await SetAnonymousAttribute(profile, BuiltInProfileAttributes.Bio, new() { ["short_bio"] = "Born in Bag End" });
        await SetAnonymousAttribute(profile, BuiltInProfileAttributes.Experience, new()
        {
            ["short_bio"] = "Carried the Ring",
            ["full_bio"] = new[] { new { type = "p", children = new[] { new { text = "All the way to Mordor" } } } },
            ["experience_link"] = "https://mordor.example/"
        });
        // the owner console saves only the fields typed in: no link, no image
        await SetAnonymousAttribute(profile, BuiltInProfileAttributes.Experience, new()
        {
            ["short_bio"] = "Gardened at Bag End",
            ["full_bio"] = new[] { new { type = "p", children = new[] { new { text = "Mostly potatoes" } } } }
        });

        using var client = Host.CreateAnonymousClient(Identities.Frodo);
        var response = await client.GetAsync("/ssr/about");
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);

        Assert.Multiple(() =>
        {
            foreach (var expected in new[]
                     {
                         "Ring-bearer of the Shire", "Born in Bag End", "Carried the Ring", "All the way to Mordor",
                         "https://mordor.example/", "Gardened at Bag End", "Mostly potatoes"
                     })
            {
                Assert.That(body, Does.Contain(expected));
            }
        });
    }

    private static async Task SetAnonymousAttribute(V2ProfileClient profile, Guid type, Dictionary<string, object> data)
    {
        var response = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = type,
            Visibility = ProfileAttributeVisibility.Anonymous,
            Data = data
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {response.StatusCode}");
    }
}
