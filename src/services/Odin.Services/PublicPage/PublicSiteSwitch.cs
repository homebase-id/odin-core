using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Odin.Core.Serialization;
using Odin.Services.Apps.Platform;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.FileSystem.Standard;
using Odin.Services.Optimization.Cdn;
using Odin.Services.Profile;
using Odin.Services.PublicPage.Profile;

namespace Odin.Services.PublicPage;

/// <summary>
/// The one answer to "is the public site shown", for every server-made public output (index head tags,
/// server-rendered pages, sitemap, feed, robots.txt). It is shown only when the plan allows a public web
/// presence and the owner hasn't disabled the site.
/// </summary>
/// <remarks>
/// The owner disables the site by saving the theme with <c>themeId</c> '0'. The browser (odin-js public-app
/// <c>App.tsx</c>) treats a missing theme or a <c>themeId</c> of '0' as disabled; this follows the same rule,
/// reading the theme as sitedata.json publishes it to anonymous visitors, so the server and the browser agree.
/// </remarks>
public class PublicSiteSwitch(
    TenantContext tenantContext,
    StandardFileSystem fileSystem,
    StaticFileContentService staticFileContentService)
{
    private const string DisabledThemeId = "0";
    private const string ThemeIdField = "themeId";
    private const int MaxThemePayloadBytes = 1024 * 1024;

    public async Task<bool> IsShownAsync(IOdinContext odinContext)
    {
        if (!tenantContext.EnablePublicWebPresence)
        {
            return false;
        }

        var themeId = await GetPublishedThemeIdAsync(odinContext);
        return !string.IsNullOrEmpty(themeId) && themeId != DisabledThemeId;
    }

    private async Task<string> GetPublishedThemeIdAsync(IOdinContext odinContext)
    {
        var drive = HomePageApp.HomePageConfigDrive;

        // Whoever calls, the answer is the anonymous one: the query sees every theme file, and the static-file
        // filter keeps only what sitedata.json would publish
        var readContext = OdinContextUpgrades.UpgradeToByPassAclCheck(drive, DrivePermission.Read, odinContext);
        var qp = new FileQueryParamsV1
        {
            TargetDrive = drive,
            FileType = [ProfileAttributeService.AttributeFileType],
            TagsMatchAtLeastOne = [ProfilePublishService.ThemeAttributeType]
        };
        var options = new QueryBatchResultOptions
        {
            IncludeHeaderContent = true,
            ExcludePreviewThumbnail = true,
            MaxRecords = int.MaxValue
        };

        var batch = await fileSystem.Query.GetBatch(drive.Alias, qp, options, readContext);

        // sitedata.json's "theme" section, of which the browser reads the first file
        var theme = staticFileContentService.Filter(batch.SearchResults).FirstOrDefault();
        if (theme == null)
        {
            return null;
        }

        var content = theme.FileMetadata.AppData.Content;
        var block = string.IsNullOrEmpty(content) ? null : OdinSystemSerializer.Deserialize<ProfileBlock>(content);
        if (block == null && theme.FileMetadata.Payloads?.Any(p => p.KeyEquals(ProfilePublishService.DefaultPayloadKey)) == true)
        {
            // a theme too big for the header rides the default payload, as odin-js saves it
            var file = new InternalDriveFileId(drive.Alias, theme.FileId);
            using var payload = await fileSystem.Storage.GetPayloadStreamAsync(file, ProfilePublishService.DefaultPayloadKey,
                null, readContext);
            payload.AssertAtMost(MaxThemePayloadBytes);
            block = await OdinSystemSerializer.Deserialize<ProfileBlock>(payload.Stream);
        }

        return block?.Data?.GetValueOrDefault(ThemeIdField)?.ToString();
    }
}
