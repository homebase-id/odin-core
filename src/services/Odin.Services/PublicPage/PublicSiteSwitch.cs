using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Services.Base;
using Odin.Services.Profile;

namespace Odin.Services.PublicPage;

public enum PublicSiteState
{
    Shown,

    /// <summary>The plan gives no public web presence</summary>
    NotAllowed,

    /// <summary>The owner disabled the site, or never picked a theme</summary>
    Disabled
}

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
public class PublicSiteSwitch(
    TenantContext tenantContext,
    ProfilePublishService profilePublishService,
    ILogger<PublicSiteSwitch> logger)
{
    private const string DisabledThemeId = "0";

    public async Task<bool> IsShownAsync() => await GetStateAsync() == PublicSiteState.Shown;

    public async Task<PublicSiteState> GetStateAsync()
    {
        if (!tenantContext.EnablePublicWebPresence)
        {
            return PublicSiteState.NotAllowed;
        }

        try
        {
            var themeId = await profilePublishService.GetPublishedThemeIdAsync(tenantContext.HostOdinId);
            return string.IsNullOrEmpty(themeId) || themeId == DisabledThemeId ? PublicSiteState.Disabled : PublicSiteState.Shown;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Every output answers the same: shown, as before the owner's switch was read, rather than one
            // output failing while another serves the site
            logger.LogWarning(e, "Could not read the published theme; treating the public site as shown");
            return PublicSiteState.Shown;
        }
    }
}
