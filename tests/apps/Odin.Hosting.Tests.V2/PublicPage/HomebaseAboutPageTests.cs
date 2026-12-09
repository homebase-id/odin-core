using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Serialization;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Contacts;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Profile;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// The server-made About page (#2287) shows the owner's public About section: short bio, bio and
/// Experience entries, including an entry saved without a link or image, one with a plain-text description,
/// and one too big for the file header.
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
        await SetAnonymousAttribute(profile, BuiltInProfileAttributes.Bio, new() { ["short_bio"] = RichText("Born in Bag End") });
        await SetAnonymousAttribute(profile, BuiltInProfileAttributes.Experience, new()
        {
            ["short_bio"] = "Carried the Ring",
            ["full_bio"] = RichText("All the way to Mordor"),
            ["experience_link"] = "https://mordor.example/"
        });
        // the owner console saves only the fields typed in: no link, no image
        await SetAnonymousAttribute(profile, BuiltInProfileAttributes.Experience, new()
        {
            ["short_bio"] = "Gardened at Bag End",
            ["full_bio"] = RichText("Mostly potatoes")
        });
        // an older description is plain text, not rich text
        await SetAnonymousAttribute(profile, BuiltInProfileAttributes.Experience, new()
        {
            ["short_bio"] = "Kept a diary",
            ["full_bio"] = "Every day, in ink"
        });
        await UploadExperienceInPayload(owner, "Wrote a long book", RichText("There and back again " + new string('.', 8000)));
        // the section is where the owner filed it: Experience entries are found under Personal Info too (#2287)
        await UploadExperienceInSection(owner, ProfileAttributeService.PersonalInfoSectionId, "Education", "Gardenschooled");
        // Status always lives under Personal Info
        await SetAnonymousAttribute(profile, BuiltInProfileAttributes.Status, new() { ["status"] = "Off on an adventure" });

        using var client = Host.CreateAnonymousClient(Identities.Frodo);
        var response = await client.GetAsync("/ssr/about");
        var html = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), html);

        // only the About section: the head also carries the published profile card's summary
        var aboutStart = html.IndexOf("<h2>Status</h2>", StringComparison.Ordinal);
        Assert.That(aboutStart, Is.GreaterThanOrEqualTo(0), html);
        var about = html[aboutStart..];
        Assert.Multiple(() =>
        {
            foreach (var expected in new[]
                     {
                         "Ring-bearer of the Shire", "Born in Bag End", "Carried the Ring", "All the way to Mordor",
                         "https://mordor.example/", "Gardened at Bag End", "Mostly potatoes", "Kept a diary",
                         "Every day, in ink", "Wrote a long book", "There and back again", "Education", "Gardenschooled",
                         "Off on an adventure"
                     })
            {
                Assert.That(about, Does.Contain(expected));
            }
        });
    }

    private static object RichText(string text) => new[] { new { type = "p", children = new[] { new { text } } } };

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

    private static async Task UploadExperienceInSection(OwnerSession owner, Guid sectionId, string title, string description)
    {
        var metadata = new UploadFileMetadata
        {
            AllowDistribution = false,
            IsEncrypted = false,
            AppData = new()
            {
                FileType = ProfileAttributeService.AttributeFileType,
                GroupId = sectionId,
                Tags = [BuiltInProfileAttributes.Experience],
                Content = OdinSystemSerializer.Serialize(new
                {
                    id = Guid.NewGuid().ToString("N"),
                    type = BuiltInProfileAttributes.Experience.ToString("N"),
                    sectionId = sectionId.ToString("N"),
                    priority = 1,
                    data = new Dictionary<string, object> { ["short_bio"] = title, ["full_bio"] = description }
                })
            },
            AccessControlList = AccessControlList.Anonymous
        };

        var response = await owner.V1.Drive.UploadNewMetadata(ContactsApp.ProfileDrive, metadata);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {response.StatusCode}");
    }

    /// <summary>An attribute too big for the header, as odin-js saves it: no header content, the JSON in the default payload</summary>
    private static async Task UploadExperienceInPayload(OwnerSession owner, string title, object description)
    {
        const string payloadKey = "dflt_key";
        var json = OdinSystemSerializer.Serialize(new
        {
            id = Guid.NewGuid().ToString("N"),
            type = BuiltInProfileAttributes.Experience.ToString("N"),
            sectionId = ProfileAttributeService.AboutSectionId.ToString("N"),
            priority = 1,
            data = new Dictionary<string, object> { ["short_bio"] = title, ["full_bio"] = description }
        });

        var metadata = new UploadFileMetadata
        {
            AllowDistribution = false,
            IsEncrypted = false,
            AppData = new()
            {
                FileType = ProfileAttributeService.AttributeFileType,
                GroupId = ProfileAttributeService.AboutSectionId,
                Tags = [BuiltInProfileAttributes.Experience]
            },
            AccessControlList = AccessControlList.Anonymous
        };
        var manifest = new UploadManifest { PayloadDescriptors = [new() { Iv = null, PayloadKey = payloadKey, Thumbnails = [] }] };
        var payloads = new List<TestPayloadDefinition>
        {
            new() { Iv = null, Key = payloadKey, ContentType = "application/json", Content = json.ToUtf8ByteArray(), Thumbnails = [] }
        };

        var response = await owner.V1.Drive.UploadNewFile(ContactsApp.ProfileDrive, metadata, manifest, payloads);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {response.StatusCode}");
    }
}
