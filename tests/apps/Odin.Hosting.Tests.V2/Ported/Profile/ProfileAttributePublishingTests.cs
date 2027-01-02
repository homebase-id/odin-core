using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Core.Serialization;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Contacts;
using Odin.Services.Drives;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Optimization.Cdn;
using Odin.Services.Profile;
using Odin.Services.PublicPage.PersonMetadata;
using Odin.Services.Apps.Platform;
using Odin.Hosting.Tests.V2.PublicPage;

namespace Odin.Hosting.Tests.V2.Ported.Profile;

/// <summary>
/// Covers <see cref="ProfilePublishService"/>: profile attribute writes made through
/// <see cref="ProfileAttributeService"/> must republish the public, static-file artifacts
/// (<c>/cdn/sitedata.json</c>, <c>/pub/image</c>, <c>/pub/profile</c>) the same way odin-js's owner-app UI
/// does today, since a server-side write bypasses that client-side publish step entirely.
/// </summary>
[TestFixture]
public class ProfileAttributePublishingTests : V2Fixture
{
    private static readonly Guid NameType = BuiltInProfileAttributes.Name;
    private static readonly Guid NicknameType = BuiltInProfileAttributes.Nickname;
    private static readonly Guid PhotoType = BuiltInProfileAttributes.Photo;
    private static readonly Guid BioType = BuiltInProfileAttributes.Bio;

    // SectionOutput/StaticFile have no [JsonPropertyName] attributes and the server serializes camelCase
    // with string enums, so plain Deserialize<> would silently leave every property null / throw on enums.
    private static readonly JsonSerializerOptions SiteDataJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [Test]
    public async Task SetAttribute_TriggeringType_RepublishesSiteDataAndProfileCard()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var profile = new V2ProfileClient(owner.Identity, owner.Factory);

        var response = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = NameType,
            Visibility = ProfileAttributeVisibility.Anonymous,
            Data = new Dictionary<string, object>
            {
                ["givenName"] = "Frodo",
                ["surname"] = "Baggins"
            }
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {response.StatusCode}");

        using var client = Host.CreateClient();

        var nameSection = await GetSiteDataSectionAsync(client, "name");
        Assert.That(nameSection.Files, Has.Count.EqualTo(1));

        var cardResp = await client.GetAsync($"https://{Identities.Frodo}/pub/profile");
        Assert.That(cardResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {cardResp.StatusCode}");
        var cardBody = await cardResp.Content.ReadAsStringAsync();
        Assert.That(cardBody, Does.Contain("Frodo Baggins"));
    }

    [Test]
    public async Task SetAttribute_NonTriggeringType_DoesNotPublishAnything()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var profile = new V2ProfileClient(owner.Identity, owner.Factory);

        var response = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = NicknameType,
            Visibility = ProfileAttributeVisibility.Anonymous,
            Data = new Dictionary<string, object> { ["nickName"] = "Underhill" }
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {response.StatusCode}");

        using var client = Host.CreateClient();

        // Nickname isn't part of odin-js's DEFAULT_SECTIONS or ProfileCardAttributeTypes -- preserving
        // today's behavior where not every attribute type triggers a republish. Nothing has ever been
        // published for this identity, so all three static files are still 404.
        var siteDataResp = await client.GetAsync($"https://{Identities.Frodo}/cdn/sitedata.json");
        Assert.That(siteDataResp.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), $"actual {siteDataResp.StatusCode}");

        var cardResp = await client.GetAsync($"https://{Identities.Frodo}/pub/profile");
        Assert.That(cardResp.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), $"actual {cardResp.StatusCode}");
    }

    [Test]
    public async Task SetPhotoAttribute_RepublishesPublicImage()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var profile = new V2ProfileClient(owner.Identity, owner.Factory);

        var thumbBytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();

        var response = await profile.SetPhotoAttributeAsync(new SetPhotoAttributeRequest
        {
            Visibility = ProfileAttributeVisibility.Anonymous,
            ContentType = "image/webp",
            Content = Enumerable.Repeat((byte)0xAB, 128).ToArray(),
            Thumbnails =
            [
                new ProfilePhotoThumbnail
                {
                    PixelWidth = 250,
                    PixelHeight = 250,
                    ContentType = "image/jpeg",
                    Content = thumbBytes
                }
            ]
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {response.StatusCode}");

        using var client = Host.CreateClient();
        var imageResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        Assert.That(imageResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {imageResp.StatusCode}");
        Assert.That(imageResp.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/jpeg"));
        Assert.That(string.Join("|", imageResp.Headers.GetValues("X-Content-Type-Options")), Is.EqualTo("nosniff"));

        var again = new HttpRequestMessage(HttpMethod.Get, $"https://{Identities.Frodo}/pub/image");
        again.Headers.TryAddWithoutValidation("If-Modified-Since", DateTimeOffset.UtcNow.AddHours(1).ToString("R"));
        var unchangedResp = await client.SendAsync(again);
        Assert.That(unchangedResp.StatusCode, Is.EqualTo(HttpStatusCode.NotModified));
        Assert.That(string.Join("|", unchangedResp.Headers.GetValues("X-Content-Type-Options")), Is.EqualTo("nosniff"));

        var bytes = await imageResp.Content.ReadAsByteArrayAsync();
        Assert.That(bytes, Is.EqualTo(thumbBytes), "the 250px thumbnail should be reused as the public image");
    }

    [Test]
    public async Task DeleteAttribute_Photo_ClearsPublicImage()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var profile = new V2ProfileClient(owner.Identity, owner.Factory);

        var thumbBytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();

        var created = await profile.SetPhotoAttributeAsync(new SetPhotoAttributeRequest
        {
            Visibility = ProfileAttributeVisibility.Anonymous,
            ContentType = "image/webp",
            Content = Enumerable.Repeat((byte)0xAB, 128).ToArray(),
            Thumbnails =
            [
                new ProfilePhotoThumbnail
                {
                    PixelWidth = 250,
                    PixelHeight = 250,
                    ContentType = "image/jpeg",
                    Content = thumbBytes
                }
            ]
        });
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {created.StatusCode}");

        using var client = Host.CreateClient();
        var imageBeforeResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        Assert.That(imageBeforeResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {imageBeforeResp.StatusCode}");
        var imageBeforeBytes = await imageBeforeResp.Content.ReadAsByteArrayAsync();

        var delete = await profile.DeleteAttributeAsync(created.Content!.Id, created.Content.VersionTag);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), $"actual {delete.StatusCode}");

        // Regression: deleting the only Anonymous-tier Photo attribute must clear /pub/image rather than
        // leaving the previously-published bytes served forever. With no image published, the endpoint
        // falls back to the anonymous default image instead of the deleted content.
        var imageAfterResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        Assert.That(imageAfterResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {imageAfterResp.StatusCode}");
        var imageAfterBytes = await imageAfterResp.Content.ReadAsByteArrayAsync();
        Assert.That(imageAfterBytes, Is.Not.EqualTo(imageBeforeBytes));
    }

    /// <summary>
    /// The owner console saves a bio as rich text; its JSON must not reach the public profile or the page. The
    /// second round is a file published before that was so, which stays until the owner next changes the profile.
    /// </summary>
    [Test]
    public async Task RichTextBio_IsPlainTextOnThePublicProfileAndHomePage()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await PublicSiteTheme.SetAsync(owner, PublicSiteTheme.VerticalPosts);
        var profile = new V2ProfileClient(owner.Identity, owner.Factory);
        var bio = new[]
        {
            new { type = "p", children = new[] { new { text = "Born in Bag End." } } },
            new { type = "p", children = new[] { new { text = "Fond of mushrooms." } } }
        };
        var set = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = BioType,
            Visibility = ProfileAttributeVisibility.Anonymous,
            Data = new Dictionary<string, object> { ["short_bio"] = bio }
        });
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        using var client = Host.CreateAnonymousClient(Identities.Frodo);
        var published = JsonSerializer.Deserialize<FrontEndProfile>(await client.GetStringAsync("/pub/profile"))!;
        Assert.That(published.Bio, Is.EqualTo("Born in Bag End. Fond of mushrooms."));
        await AssertHomePageShowsTheBio();

        published.Bio = OdinSystemSerializer.Serialize(bio);
        await Host.GetTenantScope(owner.Identity.DomainName).Resolve<StaticFileContentService>()
            .PublishProfileCardAsync(OdinSystemSerializer.Serialize(published));
        await AssertHomePageShowsTheBio();

        async Task AssertHomePageShowsTheBio()
        {
            var html = await PublicPageCall.GetAsync(Host, Identities.Frodo, "/about");
            Assert.That(html, Does.Contain("<p>Born in Bag End.</p>\n<p>Fond of mushrooms.</p>"));
            Assert.That(html, Does.Contain("\"description\":\"Born in Bag End. Fond of mushrooms.\""));
            // the data the app draws the page from has it as it is stored
            Assert.That(html[..html.IndexOf("id=\"page-data\"", StringComparison.Ordinal)], Does.Not.Contain("children"));
        }
    }

    /// <summary>The owner console leaves an empty paragraph in a bio that was emptied</summary>
    [Test]
    public async Task EmptiedRichTextBio_DoesNotHideAnotherAndShowsNoBioAlone()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await PublicSiteTheme.SetAsync(owner, PublicSiteTheme.VerticalPosts);
        var profile = new V2ProfileClient(owner.Identity, owner.Factory);
        using var client = Host.CreateAnonymousClient(Identities.Frodo);

        // on either side of the one with text, whichever the publisher reads first
        await SetBio(new[] { new { type = "p", children = new[] { new { text = "" } } } });
        Assert.That(await PublicPageCall.GetAsync(Host, Identities.Frodo, "/about"), Does.Contain("<main").And.Not.Contain("<p></p>"));

        await SetBio("A hobbit of the Shire.");
        await SetBio(new[] { new { type = "p", children = new[] { new { text = "" } } } });
        var published = JsonSerializer.Deserialize<FrontEndProfile>(await client.GetStringAsync("/pub/profile"))!;
        Assert.That(published.Bio, Is.EqualTo("A hobbit of the Shire."));

        async Task SetBio(object bio)
        {
            var response = await profile.SetAttributeAsync(new SetProfileAttributeRequest
            {
                Type = BioType,
                Visibility = ProfileAttributeVisibility.Anonymous,
                Data = new Dictionary<string, object> { ["short_bio"] = bio }
            });
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
    }

    [Test]
    public async Task DeleteAttribute_PublicBio_UpdatesProfileCard()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var profile = new V2ProfileClient(owner.Identity, owner.Factory);

        var created = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = BioType,
            Visibility = ProfileAttributeVisibility.Anonymous,
            Data = new Dictionary<string, object> { ["short_bio"] = "A hobbit of the Shire." }
        });
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var id = created.Content!.Id;

        using var client = Host.CreateClient();
        var cardBeforeResp = await client.GetAsync($"https://{Identities.Frodo}/pub/profile");
        Assert.That((await cardBeforeResp.Content.ReadAsStringAsync()), Does.Contain("A hobbit of the Shire."));

        var delete = await profile.DeleteAttributeAsync(id, created.Content.VersionTag);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), $"actual {delete.StatusCode}");

        var cardAfterResp = await client.GetAsync($"https://{Identities.Frodo}/pub/profile");
        Assert.That(cardAfterResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await cardAfterResp.Content.ReadAsStringAsync()), Does.Not.Contain("A hobbit of the Shire."));
    }

    [Test]
    public async Task SetAttribute_Name_NoPhoto_PublishesInitialsAvatar()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var profile = new V2ProfileClient(owner.Identity, owner.Factory);

        var response = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = NameType,
            Visibility = ProfileAttributeVisibility.Anonymous,
            Data = new Dictionary<string, object>
            {
                ["givenName"] = "Frodo",
                ["surname"] = "Baggins"
            }
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {response.StatusCode}");

        using var client = Host.CreateClient();
        var imageResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        Assert.That(imageResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {imageResp.StatusCode}");
        Assert.That(imageResp.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/png"));
    }

    [Test]
    public async Task SetAttribute_Name_NoPhoto_LinkPreviewAliasAlsoGetsInitialsAvatar()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var profile = new V2ProfileClient(owner.Identity, owner.Factory);

        var response = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = NameType,
            Visibility = ProfileAttributeVisibility.Anonymous,
            Data = new Dictionary<string, object>
            {
                ["givenName"] = "Frodo",
                ["surname"] = "Baggins"
            }
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {response.StatusCode}");

        using var client = Host.CreateClient();

        // The avatar is a real PNG (not SVG), so unlike an SVG fallback it's safe to serve from the
        // link-preview (og:image) alias too -- both routes should return the exact same bytes.
        var imageResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        Assert.That(imageResp.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/png"));
        var imageBytes = await imageResp.Content.ReadAsByteArrayAsync();

        var linkPreviewResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image.jpg");
        Assert.That(linkPreviewResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {linkPreviewResp.StatusCode}");
        Assert.That(linkPreviewResp.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/png"));
        var linkPreviewBytes = await linkPreviewResp.Content.ReadAsByteArrayAsync();

        Assert.That(linkPreviewBytes, Is.EqualTo(imageBytes));
    }

    [Test]
    public async Task DeleteAttribute_Photo_WithNameSet_FallsBackToInitialsAvatar()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var profile = new V2ProfileClient(owner.Identity, owner.Factory);

        var nameResponse = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = NameType,
            Visibility = ProfileAttributeVisibility.Anonymous,
            Data = new Dictionary<string, object>
            {
                ["givenName"] = "Frodo",
                ["surname"] = "Baggins"
            }
        });
        Assert.That(nameResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {nameResponse.StatusCode}");

        var thumbBytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();

        var created = await profile.SetPhotoAttributeAsync(new SetPhotoAttributeRequest
        {
            Visibility = ProfileAttributeVisibility.Anonymous,
            ContentType = "image/webp",
            Content = Enumerable.Repeat((byte)0xAB, 128).ToArray(),
            Thumbnails =
            [
                new ProfilePhotoThumbnail
                {
                    PixelWidth = 250,
                    PixelHeight = 250,
                    ContentType = "image/jpeg",
                    Content = thumbBytes
                }
            ]
        });
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {created.StatusCode}");

        using var client = Host.CreateClient();
        var imageBeforeResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        Assert.That(imageBeforeResp.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/jpeg"));

        var delete = await profile.DeleteAttributeAsync(created.Content!.Id, created.Content.VersionTag);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), $"actual {delete.StatusCode}");

        var imageAfterResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        Assert.That(imageAfterResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {imageAfterResp.StatusCode}");
        Assert.That(imageAfterResp.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/png"),
            "with a Name attribute still set, deleting the photo should fall back to the initials avatar, not the generic silhouette");
    }

    [Test]
    public async Task SetAttribute_Name_ConnectedVisibility_NoPhoto_FallsBackToDomainAvatarNotName()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var app = await AppSession.SetupAsync(owner, ContactsApp.ProfileDrive,
            DrivePermission.Read, [PermissionKeys.ManageProfile]);
        var profile = new V2ProfileClient(app.Identity, app.Factory);
        var circleId = await CreateCircleAsync(owner);

        var response = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = NameType,
            Visibility = ProfileAttributeVisibility.Connected,
            CircleIds = [circleId],
            Data = new Dictionary<string, object> { ["givenName"] = "Secret" }
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {response.StatusCode}");

        using var client = Host.CreateClient();
        var imageResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        Assert.That(imageResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {imageResp.StatusCode}");

        // A Connected (non-Anonymous) Name attribute must not leak into the public avatar -- it falls
        // back to the domain-derived avatar (odin-js's own last-resort) rather than the "Secret" name,
        // and rather than the generic silhouette (since a domain-derived avatar is always available).
        Assert.That(imageResp.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/png"));
        InitialsAvatarGenerator.TryGenerateFromDomain(Identities.Frodo, out var expectedPngBase64);
        var actualBytes = await imageResp.Content.ReadAsByteArrayAsync();
        Assert.That(actualBytes, Is.EqualTo(Convert.FromBase64String(expectedPngBase64!)));
    }

    [Test]
    public async Task SetAttribute_Name_Changed_RegeneratesInitialsAvatar()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var profile = new V2ProfileClient(owner.Identity, owner.Factory);

        var created = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = NameType,
            Visibility = ProfileAttributeVisibility.Anonymous,
            Data = new Dictionary<string, object>
            {
                ["givenName"] = "Frodo",
                ["surname"] = "Baggins"
            }
        });
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {created.StatusCode}");

        using var client = Host.CreateClient();
        var imageBeforeResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        var imageBeforeBytes = await imageBeforeResp.Content.ReadAsByteArrayAsync();

        var updated = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Id = created.Content!.Id,
            ExpectedVersionTag = created.Content.VersionTag,
            Type = NameType,
            Visibility = ProfileAttributeVisibility.Anonymous,
            Data = new Dictionary<string, object>
            {
                ["givenName"] = "Samwise",
                ["surname"] = "Gamgee"
            }
        });
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {updated.StatusCode}");

        var imageAfterResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        var imageAfterBytes = await imageAfterResp.Content.ReadAsByteArrayAsync();
        Assert.That(imageAfterBytes, Is.Not.EqualTo(imageBeforeBytes),
            "changing the Name attribute should regenerate the initials avatar");
    }

    [Test]
    public async Task SetAttribute_ConnectedVisibility_RepublishesButExcludesEncryptedContent()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var app = await AppSession.SetupAsync(owner, ContactsApp.ProfileDrive,
            DrivePermission.Read, [PermissionKeys.ManageProfile]);
        var profile = new V2ProfileClient(app.Identity, app.Factory);
        var circleId = await CreateCircleAsync(owner);

        var response = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = NameType,
            Visibility = ProfileAttributeVisibility.Connected,
            CircleIds = [circleId],
            Data = new Dictionary<string, object> { ["givenName"] = "Secret" }
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {response.StatusCode}");

        using var client = Host.CreateClient();

        // The write is of a triggering type, so sitedata.json still gets rebuilt -- but this attribute is
        // Connected (encrypted at rest), so it's filtered out of the public output (same filter
        // StaticFileContentService already applies when serving these sections).
        var nameSection = await GetSiteDataSectionAsync(client, "name");
        Assert.That(nameSection.Files, Is.Empty, "a Connected (encrypted) attribute must not appear in the public sitedata.json");
    }

    [Test]
    public async Task ThemeAttribute_WrittenByAppOnHomePageDrive_RepublishesSiteDataTheme()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var app = await AppSession.SetupAsync(owner, HomePageApp.HomePageConfigDrive, DrivePermission.Write);

        var created = await app.V1.Drive.UploadNewMetadata(HomePageApp.HomePageConfigDrive,
            PublicSiteTheme.Metadata("555", "poster"));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {created.StatusCode}");

        using var client = Host.CreateClient();
        var themeBefore = await GetSiteDataSectionAsync(client, "theme");
        Assert.That(themeBefore.Files, Has.Count.EqualTo(1));
        Assert.That(themeBefore.Files[0].Header.FileMetadata.AppData.Content, Does.Contain("\"cardDesign\":\"poster\""));

        var updated = await app.V1.Drive.UpdateExistingMetadata(created.Content!.File, created.Content.NewVersionTag,
            PublicSiteTheme.Metadata("555", "dossier"));
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {updated.StatusCode}");

        var themeAfter = await GetSiteDataSectionAsync(client, "theme");
        Assert.That(themeAfter.Files, Has.Count.EqualTo(1));
        Assert.That(themeAfter.Files[0].Header.FileMetadata.AppData.Content, Does.Contain("\"cardDesign\":\"dossier\""));
    }

    [Test]
    public async Task NonThemeAttribute_OnHomePageDrive_DoesNotPublishSiteData()
    {
        var owner = await LoginAsOwner(Identities.Frodo);

        var created = await owner.V1.Drive.UploadNewMetadata(HomePageApp.HomePageConfigDrive,
            PublicSiteTheme.Metadata("555", "poster", Guid.NewGuid()));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {created.StatusCode}");

        using var client = Host.CreateClient();
        var siteDataResp = await client.GetAsync($"https://{Identities.Frodo}/cdn/sitedata.json");
        Assert.That(siteDataResp.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), $"actual {siteDataResp.StatusCode}");
    }


    // #2090: the publish query used to cap the raw rows at one and filter for public after, so a newer
    // non-public attribute hid an older public one and /pub/image silently fell back to initials.

    [Test]
    public async Task NewerNonPublicPhoto_DoesNotHideOlderPublicPhoto()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var app = await AppSession.SetupAsync(owner, ContactsApp.ProfileDrive,
            DrivePermission.Read, [PermissionKeys.ManageProfile]);
        var profile = new V2ProfileClient(app.Identity, app.Factory);
        var circleId = await CreateCircleAsync(owner);

        var publicThumb = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        var publicPhoto = await profile.SetPhotoAttributeAsync(PhotoRequest(publicThumb, ProfileAttributeVisibility.Anonymous));
        Assert.That(publicPhoto.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {publicPhoto.StatusCode}");

        var circleThumb = Enumerable.Range(100, 64).Select(i => (byte)i).ToArray();
        var circlePhoto = await profile.SetPhotoAttributeAsync(
            PhotoRequest(circleThumb, ProfileAttributeVisibility.Connected, [circleId]));
        Assert.That(circlePhoto.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {circlePhoto.StatusCode}");

        using var client = Host.CreateClient();
        var imageResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        Assert.That(imageResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {imageResp.StatusCode}");
        Assert.That(imageResp.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/jpeg"),
            "the older public photo should be published, not the initials fallback");
        Assert.That(await imageResp.Content.ReadAsByteArrayAsync(), Is.EqualTo(publicThumb));
    }

    [Test]
    public async Task NewerNonPublicName_DoesNotHideOlderPublicNameInInitialsAvatar()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var app = await AppSession.SetupAsync(owner, ContactsApp.ProfileDrive,
            DrivePermission.Read, [PermissionKeys.ManageProfile]);
        var profile = new V2ProfileClient(app.Identity, app.Factory);
        var circleId = await CreateCircleAsync(owner);

        var publicName = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = NameType,
            Visibility = ProfileAttributeVisibility.Anonymous,
            Data = new Dictionary<string, object> { ["givenName"] = "Frodo", ["surname"] = "Baggins" }
        });
        Assert.That(publicName.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {publicName.StatusCode}");

        var circleName = await profile.SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = NameType,
            Visibility = ProfileAttributeVisibility.Connected,
            CircleIds = [circleId],
            Data = new Dictionary<string, object> { ["givenName"] = "Secret", ["surname"] = "Name" }
        });
        Assert.That(circleName.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {circleName.StatusCode}");

        using var client = Host.CreateClient();
        var imageResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        Assert.That(imageResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {imageResp.StatusCode}");

        InitialsAvatarGenerator.TryGenerate("Frodo", "Baggins", Identities.Frodo, out var expectedPngBase64);
        Assert.That(await imageResp.Content.ReadAsByteArrayAsync(), Is.EqualTo(Convert.FromBase64String(expectedPngBase64!)),
            "the initials should come from the public Name, not the newer circle-only one");
    }

    [Test]
    public async Task OnlyNonPublicPhotos_StillPublishesFallback()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var app = await AppSession.SetupAsync(owner, ContactsApp.ProfileDrive,
            DrivePermission.Read, [PermissionKeys.ManageProfile]);
        var profile = new V2ProfileClient(app.Identity, app.Factory);
        var circleId = await CreateCircleAsync(owner);

        var circleThumb = Enumerable.Range(100, 64).Select(i => (byte)i).ToArray();
        var circlePhoto = await profile.SetPhotoAttributeAsync(
            PhotoRequest(circleThumb, ProfileAttributeVisibility.Connected, [circleId]));
        Assert.That(circlePhoto.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {circlePhoto.StatusCode}");

        using var client = Host.CreateClient();
        var imageResp = await client.GetAsync($"https://{Identities.Frodo}/pub/image");
        Assert.That(imageResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {imageResp.StatusCode}");
        Assert.That(imageResp.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/png"));

        InitialsAvatarGenerator.TryGenerateFromDomain(Identities.Frodo, out var expectedPngBase64);
        Assert.That(await imageResp.Content.ReadAsByteArrayAsync(), Is.EqualTo(Convert.FromBase64String(expectedPngBase64!)));
    }

    private static SetPhotoAttributeRequest PhotoRequest(byte[] thumb, ProfileAttributeVisibility visibility,
        List<Guid> circleIds = null) => new()
    {
        Visibility = visibility,
        CircleIds = circleIds,
        ContentType = "image/webp",
        Content = Enumerable.Repeat((byte)0xAB, 128).ToArray(),
        Thumbnails =
        [
            new ProfilePhotoThumbnail
            {
                PixelWidth = 250,
                PixelHeight = 250,
                ContentType = "image/jpeg",
                Content = thumb
            }
        ]
    };

    private static async Task<Guid> CreateCircleAsync(OwnerSession owner)
    {
        var circleId = Guid.NewGuid();
        await owner.Admin.CreateCircle(circleId, "Friends",
            TestUtils.CreatePermissionGrantRequest(ContactsApp.ProfileDrive, DrivePermission.None));
        return circleId;
    }

    private static async Task<SectionOutput> GetSiteDataSectionAsync(HttpClient client, string name)
    {
        var resp = await client.GetAsync($"https://{Identities.Frodo}/cdn/sitedata.json");
        Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {resp.StatusCode}");
        var sections = JsonSerializer.Deserialize<List<SectionOutput>>(await resp.Content.ReadAsStringAsync(), SiteDataJsonOptions)!;
        var section = sections.SingleOrDefault(s => s.Name == name);
        Assert.That(section, Is.Not.Null, $"sitedata.json should carry a '{name}' section");
        return section!;
    }
}
