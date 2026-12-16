#nullable enable
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Odin.Core.Time;
using Odin.Hosting.Controllers.Base;
using Odin.Services;
using Odin.Services.Authentication.Owner;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Configuration;
using Odin.Services.Configuration.VersionUpgrade;

namespace Odin.Hosting.Controllers.OwnerToken.DataConversion
{
    [ApiController]
    [Route(OwnerApiPathConstants.DataConversion)]
    [AuthorizeValidOwnerToken]
    [ApiExplorerSettings(GroupName = "owner-v1")]
    public class OwnerDataConversionController(
        TenantConfigService configService,
        VersionUpgradeScheduler versionUpgradeScheduler) : OdinControllerBase
    {
        [HttpPost("force-version-number")]
        public async Task<IActionResult> ForceVersionReset([FromQuery] int version)
        {
            var result = await configService.ForceVersionNumberAsync(version);
            return Ok(result);
        }

        [HttpPost("force-version-upgrade")]
        public async Task<IActionResult> ForceVersionUpgrade()
        {
            var value = Request.Cookies[OwnerAuthConstants.CookieName];
            if (ClientAuthenticationToken.TryParse(value, out var result))
            {
                await versionUpgradeScheduler.EnsureScheduledAsync(result, WebOdinContext, force: true);
                return Ok();
            }

            return BadRequest();
        }

        /// <summary>
        /// Read-only, and exempt from <c>VersionUpgradeMiddleware</c>'s 503: this is how a client
        /// finds out what an upgrade is doing, so it has to answer while one is running.
        /// </summary>
        public const string VersionInfoEndpoint = "data-version-info";

        [HttpGet(VersionInfoEndpoint)]
        public async Task<ActionResult<VersionInfoResult>> GetVersionInfo()
        {
            return await VersionInfoResult.ReadAsync(configService, versionUpgradeScheduler);
        }
    }
}

public class VersionInfoResult
{
    /// <summary>The identity's data version and its upgrade, as the V1 and V2 version-info endpoints answer it.</summary>
    public static async Task<VersionInfoResult> ReadAsync(TenantConfigService configService, VersionUpgradeScheduler scheduler)
    {
        var tenantVersionInfo = await configService.GetVersionInfoAsync();
        var (requiresUpgrade, tenantVersion, failureInfo) = await scheduler.RequiresUpgradeAsync();

        return new VersionInfoResult
        {
            UpgradeState = scheduler.GetUpgradeState(requiresUpgrade, tenantVersion, failureInfo),
            RequiresUpgrade = requiresUpgrade,
            // An identity not yet set up never upgrades (RequiresUpgradeAsync)
            UpgradeLevel = await configService.IsIdentityServerConfiguredAsync()
                ? DataUpgradeLevels.Waiting(tenantVersion)
                : DataUpgradeLevel.None,
            ServerDataVersionNumber = Version.DataVersionNumber,
            ActualDataVersionNumber = tenantVersionInfo.DataVersionNumber,
            LastUpgraded = tenantVersionInfo.LastUpgraded,
            FailedDataVersionNumber = failureInfo?.FailedDataVersionNumber,
            LastAttempted = failureInfo?.LastAttempted,
            FailedBuildVersion = failureInfo?.BuildVersion,
            FailureCorrelationId = failureInfo?.CorrelationId
        };
    }

    /// <summary>
    /// What the upgrade is doing. Prefer this over <see cref="RequiresUpgrade"/>, which cannot tell
    /// "needed but not started" from "running" from "gave up".
    /// </summary>
    public UpgradeState UpgradeState { get; init; }

    /// <remarks>
    /// Kept for callers written before <see cref="UpgradeState"/> existed; it is the version
    /// comparison only, and says nothing about whether the server is currently refusing requests.
    /// </remarks>
    public bool RequiresUpgrade { get; init; }

    /// <summary>
    /// The most a waiting step asks, whatever <see cref="UpgradeState"/> says (a Nudge step that failed on this build is
    /// still "nudge" here; apps go by X-UPGRADE-LEVEL, sent only with X-REQUIRES-UPGRADE).
    /// <see cref="DataUpgradeLevel.Optional"/> alone leaves <see cref="UpgradeState"/>
    /// up to date, and a client says nothing.
    /// </summary>
    public DataUpgradeLevel UpgradeLevel { get; init; }

    public int ServerDataVersionNumber { get; init; }

    /// <summary>
    /// The version number of the data structure for this tenant
    /// </summary>
    public int ActualDataVersionNumber { get; init; }

    public UnixTimeUtc LastUpgraded { get; init; }

    public int? FailedDataVersionNumber { get; init; }

    public UnixTimeUtc? LastAttempted { get; init; }

    public string? FailedBuildVersion { get; init; }
    public string? FailureCorrelationId { get; set; }
}