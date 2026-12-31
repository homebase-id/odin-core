using System;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core.Serialization;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Profile;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// The home page's theme, as the owner console saves it. A test home has none, and without one the public site
/// isn't shown (#2288), so a test that reads a public page sets one first.
/// </summary>
public static class PublicSiteTheme
{
    /// <summary>odin-js HomePageTheme.VerticalPosts, the theme a new home is set up with</summary>
    public const string VerticalPosts = "222";

    /// <summary>"Disable public site" in the owner console</summary>
    public const string Disabled = "0";

    public static async Task<UploadResult> SetAsync(OwnerSession owner, string themeId)
    {
        var response = await owner.V1.Drive.UploadNewMetadata(HomePageApp.HomePageConfigDrive, Metadata(themeId));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {response.StatusCode}");
        return response.Content!;
    }

    /// <summary>
    /// A theme file holding <paramref name="content"/> as is, for content the owner console wouldn't write: a new one,
    /// or a new version of <paramref name="theme"/>
    /// </summary>
    public static async Task<UploadResult> SetRawAsync(OwnerSession owner, string content, UploadResult theme = null)
    {
        var metadata = Metadata(VerticalPosts);
        metadata.AppData.Content = content;
        var response = theme == null
            ? await owner.V1.Drive.UploadNewMetadata(HomePageApp.HomePageConfigDrive, metadata)
            : await owner.V1.Drive.UpdateExistingMetadata(theme.File, theme.NewVersionTag, metadata);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"actual {response.StatusCode}");
        return response.Content!;
    }

    /// <summary>The theme file; <paramref name="type"/> other than the theme's makes a non-theme attribute on the same drive</summary>
    public static UploadFileMetadata Metadata(string themeId, string cardDesign = null, Guid? type = null) => new()
    {
        AllowDistribution = false,
        IsEncrypted = false,
        AppData = new()
        {
            FileType = ProfileAttributeService.AttributeFileType,
            Tags = [type ?? ProfilePublishService.ThemeAttributeType],
            Content = OdinSystemSerializer.Serialize(new
            {
                type = (type ?? ProfilePublishService.ThemeAttributeType).ToString("N"),
                priority = 1,
                data = new { themeId, cardDesign }
            })
        },
        AccessControlList = AccessControlList.Anonymous
    };
}
