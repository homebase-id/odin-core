using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Odin.Core.Cryptography.Crypto;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.JobManagement;

namespace Odin.Services.Configuration.VersionUpgrade;

/// <summary>
/// Used to handle upgrades to data for each tenant based on the version number
/// </summary>
public sealed class VersionUpgradeScheduler(
    OdinConfiguration config,
    TenantConfigService configService,
    TenantContext tenantContext,
    ILogger<VersionUpgradeScheduler> logger,
    IJobManager jobManager,
    VersionUpgradeRunState runState)
{
    private readonly IJobManager _jobManager = jobManager;

    public async Task EnsureScheduledAsync(
        ClientAuthenticationToken token,
        IOdinContext odinContext,
        bool force = false)
    {
        if (!odinContext.Caller.HasMasterKey)
        {
            logger.LogDebug("VersionUpgradeScheduler -> Caller does not have master key");
            return;
        }

        if (string.IsNullOrEmpty(odinContext.Tenant.DomainName))
        {
            logger.LogDebug("VersionUpgradeScheduler -> No tenant domain name");
            return;
        }

        var (upgradeRequired, currentVersion, failureInfo) = await RunsAtOwnerLoginAsync();

        if (force)
        {
            logger.LogDebug("VersionUpgradeScheduler -> Tenant is on v{cv}.  Forcing version upgrade", currentVersion);
        }
        else 
        {
            if (!upgradeRequired)
            {
                var failureText = "";
                if (failureInfo != null)
                {
                    failureText = $"(Failure Info: {failureInfo.BuildVersion} " +
                                  $"Last Attempt: {failureInfo.LastAttempted} " +
                                  $"Failed version: {failureInfo.FailedDataVersionNumber})";
                }

                logger.LogDebug("VersionUpgradeScheduler -> Tenant is on v{cv}.  Upgrade not required {fi}", currentVersion, failureText);
                return;
            }
        }

        var job = _jobManager.NewJob<VersionUpgradeJob>(tenantContext.DotYouRegistryId);

        var (iv, encryptedToken) = AesCbc.Encrypt(token.ToPortableBytes(), tenantContext.TemporalEncryptionKey);

        job.Data = new VersionUpgradeJobData()
        {
            Iv = iv,
            Tenant = odinContext.Tenant,
            EncryptedToken = encryptedToken,
            TestMode = config.Development.VersionUpgradeTestModeEnabled
        };

        logger.LogInformation("Scheduling version upgrade job. Tenant current version: {cv}.", currentVersion);
        await _jobManager.ScheduleJobAsync(job, new JobSchedule
        {
            RunAt = DateTimeOffset.Now,
            MaxAttempts = 20,
            RetryDelay = TimeSpan.FromSeconds(3),
            OnSuccessDeleteAfter = TimeSpan.FromMinutes(0),
            OnFailureDeleteAfter = TimeSpan.FromMinutes(0),
        });
    }

    /// <summary>
    /// What the upgrade is doing, as one value. See <see cref="UpgradeState"/> for why the signals
    /// this folds together are a trap to hand out separately.
    /// </summary>
    public async Task<UpgradeState> GetUpgradeStateAsync()
    {
        var (requiresUpgrade, tenantVersion, failureInfo) = await RequiresUpgradeAsync();
        return GetUpgradeState(requiresUpgrade, tenantVersion, failureInfo);
    }

    /// <summary>
    /// <see cref="GetUpgradeStateAsync"/> for a caller that has already asked
    /// <see cref="RequiresUpgradeAsync"/> -- the version-info endpoint is polled every few seconds
    /// while an upgrade runs, and asking twice per request to answer one question is a waste.
    /// </summary>
    public UpgradeState GetUpgradeState(
        bool requiresUpgrade,
        int tenantVersion,
        FailedUpgradeVersionInfo failureInfo)
    {
        if (runState.IsRunning)
        {
            return UpgradeState.Running;
        }

        // Failed whether or not a new build will try again: RequiresUpgradeAsync also says no when the last attempt
        // failed on the build that is running, and the wait is then for a new build rather than for a job.  The data is
        // still behind, though, and reporting that as up to date is how a client ends up waiting for something that is
        // over.  Not when only steps that block nothing wait (Optional, Nudge): the owner console sends every app sign-in
        // to the upgrade page on any other state, so a failed one stays up to date on this build, and the next build's
        // owner login tries it again (a Nudge one is pending again then).  Its version settings show the failed version
        if (failureInfo != null && DataUpgradeLevels.Blocks(tenantVersion))
        {
            return UpgradeState.Failed;
        }

        return requiresUpgrade ? UpgradeState.Pending : UpgradeState.UpToDate;
    }

    /// <summary>Whether clients are told of an upgrade (<see cref="DataUpgradeLevels.IsAnnounced(int)"/>).</summary>
    public Task<(bool requiresUpgrade, int tenantVersion, FailedUpgradeVersionInfo failureInfo)> RequiresUpgradeAsync() =>
        CheckUpgradeAsync(announcedOnly: true);

    /// <summary>Whether the owner's login starts an upgrade: when any step waits, an Optional one too.</summary>
    public Task<(bool requiresUpgrade, int tenantVersion, FailedUpgradeVersionInfo failureInfo)> RunsAtOwnerLoginAsync() =>
        CheckUpgradeAsync(announcedOnly: false);

    private async Task<(bool requiresUpgrade, int tenantVersion, FailedUpgradeVersionInfo failureInfo)> CheckUpgradeAsync(
        bool announcedOnly)
    {
        var currentVersion = (await configService.GetVersionInfoAsync()).DataVersionNumber;
        var failure = await configService.GetVersionFailureInfoAsync();

        var isConfigured = await configService.IsIdentityServerConfiguredAsync();
        if (!isConfigured)
        {
            // no need to upgrade on unconfigured identity
            return (requiresUpgrade: false, currentVersion, failure);
        }

        bool upgradeRequired;
        var versionTooLow = announcedOnly
            ? DataUpgradeLevels.IsAnnounced(currentVersion)
            : currentVersion < Version.DataVersionNumber;
        if (failure == null)
        {
            upgradeRequired = versionTooLow;
        }
        else
        {
            upgradeRequired = versionTooLow && failure.BuildVersion != Version.VersionText;
        }

        return (upgradeRequired, currentVersion, failure);
    }

    /// <summary>
    /// The gate: whether a step that blocks (<see cref="DataUpgradeLevels.Blocks(int)"/>, a Required one) waits for this
    /// identity's data.  Sending, receiving and accepting a connection request, an introduction's preflight and a shard
    /// holder's readiness refuse on it; a step that blocks nothing (Optional, Nudge) doesn't count.
    /// </summary>
    /// <remarks>
    /// Connecting is why it exists: a connection's grants, on both sides, are the Connect circles, and stored circles
    /// only become Connect circles in v17 -&gt; v18, so on older data a connection is made with no grants at all and every
    /// write the other side makes is refused (#2105).  Unlike <see cref="RequiresUpgradeAsync"/>, also after the upgrade
    /// failed on this build: the data is still that old.  An identity not yet set up is not blocked; it has its own
    /// refusals.
    /// </remarks>
    public async Task<bool> IsBlockedByUpgradeAsync()
    {
        return await configService.IsIdentityServerConfiguredAsync() &&
               DataUpgradeLevels.Blocks((await configService.GetVersionInfoAsync()).DataVersionNumber);
    }

    public static void SetRequiresUpgradeResponse(HttpContext context)
    {
        context.Response.Headers.Append(OdinHeaderNames.RequiresUpgrade, bool.TrueString);
        // context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
    }
}