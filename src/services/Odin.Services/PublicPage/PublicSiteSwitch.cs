using System.Threading.Tasks;
using Odin.Services.Base;
using Odin.Services.Profile;

namespace Odin.Services.PublicPage;

/// <summary>
/// The one answer to "is the public site shown", for every server-made public output (index head tags,
/// server-rendered pages, sitemap, feed, robots.txt). It is shown only when the plan allows a public web
/// presence and the owner hasn't disabled the site.
/// </summary>
/// <remarks>
/// The owner disables the site by saving the theme with <c>themeId</c> '0'. The browser (odin-js public-app
/// <c>App.tsx</c>) treats a missing theme or a <c>themeId</c> of '0' as disabled; this follows the same rule,
/// on the theme sitedata.json publishes to anonymous visitors, so the server and the browser agree.
/// </remarks>
public class PublicSiteSwitch(TenantContext tenantContext, ProfilePublishService profilePublishService)
{
    private const string DisabledThemeId = "0";

    public async Task<bool> IsShownAsync()
    {
        if (!tenantContext.EnablePublicWebPresence)
        {
            return false;
        }

        var themeId = await profilePublishService.GetPublishedThemeIdAsync(tenantContext.HostOdinId);
        return !string.IsNullOrEmpty(themeId) && themeId != DisabledThemeId;
    }
}
