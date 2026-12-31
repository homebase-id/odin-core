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
    public async Task<bool> IsShownAsync() => (await GetStateAsync()).State == PublicSiteState.Shown;

    /// <summary>
    /// Whether the site is shown, and the file of its homepage when that is a free page
    /// (<see cref="FreePage.FreePages"/>)
    /// </summary>
    public async Task<(PublicSiteState State, Guid? FreePageFileId)> GetStateAsync()
    {
        if (!tenantContext.EnablePublicWebPresence)
        {
            return (PublicSiteState.NotAllowed, null);
        }

        try
        {
            var site = await profilePublishService.GetPublishedSiteAsync(tenantContext.HostOdinId);
            return site == null ? (PublicSiteState.Disabled, null) : (PublicSiteState.Shown, site.FreePageFileId);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Every output answers the same: shown, as before the owner's switch was read, rather than one
            // output failing while another serves the site
            logger.LogWarning(e, "Could not read the published theme; treating the public site as shown");
            return (PublicSiteState.Shown, null);
        }
    }
}
