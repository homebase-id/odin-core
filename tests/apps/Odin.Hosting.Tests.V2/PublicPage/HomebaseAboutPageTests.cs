using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core.Serialization;
using Odin.Hosting.Tests._Universal.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Profile;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// The server-made About page (#2287) shows the owner's public About section: short bio, bio and
/// Experience entries, including an Experience entry saved without a link or image.
/// </summary>
[TestFixture]
public class HomebaseAboutPageTests : V2Fixture
{
    // odin-js BuiltInAttributes
    private const string BioSummaryType = "1d89f51a-6e42-4074-8d6b-60916c0eec9a";
    private const string FullBioType = "2cd30a58568dc333237944481aeb9ff1"; // toGuidId('short_bio')
    private const string ExperienceType = "65635623682c2fadd2767d424f53690f"; // toGuidId('full_bio')

    [Test]
    public async Task AboutPageShowsThePublicAboutSection()
    {
        var owner = await LoginAsOwner(Identities.Frodo);

        await UploadAboutAttribute(owner.V1.Drive, BioSummaryType, new() { ["short_bio"] = "Ring-bearer of the Shire" });
        await UploadAboutAttribute(owner.V1.Drive, FullBioType, new() { ["short_bio"] = "Born in Bag End" });
        await UploadAboutAttribute(owner.V1.Drive, ExperienceType, new()
        {
            ["short_bio"] = "Carried the Ring",
            ["full_bio"] = new[] { new { type = "p", children = new[] { new { text = "All the way to Mordor" } } } },
            ["experience_link"] = "https://mordor.example/"
        });
        // the owner console saves only the fields typed in: no link, no image
        await UploadAboutAttribute(owner.V1.Drive, ExperienceType, new()
        {
            ["short_bio"] = "Gardened at Bag End",
            ["full_bio"] = new[] { new { type = "p", children = new[] { new { text = "Mostly potatoes" } } } }
        });

        using var client = Host.CreateAnonymousClient(Identities.Frodo);
        var response = await client.GetAsync("/ssr/about");
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);

        Assert.That(body, Does.Contain("Ring-bearer of the Shire"));
        Assert.That(body, Does.Contain("Born in Bag End"));
        Assert.That(body, Does.Contain("Carried the Ring"));
        Assert.That(body, Does.Contain("All the way to Mordor"));
        Assert.That(body, Does.Contain("https://mordor.example/"));
        Assert.That(body, Does.Contain("Gardened at Bag End"));
        Assert.That(body, Does.Contain("Mostly potatoes"));
    }

    private static async Task UploadAboutAttribute(UniversalDriveApiClient driveClient, string type, Dictionary<string, object> data)
    {
        var content = OdinSystemSerializer.Serialize(new
        {
            id = System.Guid.NewGuid().ToString("N"),
            profileId = ContactsApp.ProfileDrive.Alias.ToString(),
            type,
            sectionId = ProfileAttributeService.AboutSectionId.ToString("N"),
            priority = 1,
            data
        });

        var fileMetadata = new UploadFileMetadata
        {
            AllowDistribution = false,
            IsEncrypted = false,
            AppData = new()
            {
                Content = content,
                FileType = ProfileAttributeService.AttributeFileType,
                GroupId = ProfileAttributeService.AboutSectionId
            },
            AccessControlList = new AccessControlList { RequiredSecurityGroup = SecurityGroupType.Anonymous }
        };

        var response = await driveClient.UploadNewMetadata(ContactsApp.ProfileDrive, fileMetadata);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }
}
