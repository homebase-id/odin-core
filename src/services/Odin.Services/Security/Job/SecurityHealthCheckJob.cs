using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Core.Logging.Hostname;
using Odin.Core.Serialization;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Certificate;
using Odin.Services.Configuration;
using Odin.Services.Drives;
using Odin.Services.Dns.Health;
using Odin.Services.Drives.Management;
using Odin.Services.JobManagement;
using Odin.Services.JobManagement.Jobs;
using Odin.Services.Security.Email;
using Odin.Services.Security.Health;
using Odin.Services.Tenant.Container;
using Odin.Services.Apps.Platform;

namespace Odin.Services.Security.Job;

#nullable enable

public class SecurityHealthCheckJobData
{
    public OdinId Tenant { get; init; }
    public bool Force { get; set; }
}

// ReSharper disable once ClassNeverInstantiated.Global (well, it is done so by DI)
public class SecurityHealthCheckJob(
    IMultiTenantContainer tenantContainer,
    ICertificateStore certificateStore,
    ILogger<SecurityHealthCheckJob> logger) : AbstractJob
{
    public static readonly Guid JobTypeId = Guid.Parse("5a42cc65-d2ca-4d41-b741-b4168cab7211");
    public override string JobType => JobTypeId.ToString();

    public SecurityHealthCheckJobData Data { get; set; } = new();

    public override async Task<JobExecutionResult> Run(CancellationToken cancellationToken)
    {
        try
        {
            if (!Data.Tenant.HasValue())
            {
                logger.LogError("Security health check job received empty tenant; aborting");
                return JobExecutionResult.Abort();
            }

            // Sanity: Make sure we have a certificate for the domain before processing the outbox.
            // Missing certificate can happen in rare, temporary, situations if the certificate has expired
            // or has not yet been created.
            if (await certificateStore.GetCertificateAsync(Data.Tenant) == null)
            {
                logger.LogInformation("No certificate found for domain {domain}. Waiting one minute", Data.Tenant);
                return JobExecutionResult.Defer(DateTimeOffset.UtcNow.AddMinutes(1));
            }

            var tenantScope = tenantContainer.LookupTenantScope(Data.Tenant!);
            if (tenantScope == null)
            {
                return JobExecutionResult.Abort();
            }

            // Create a new lifetime scope for the tenant so db connections are isolated
            await using var scope = tenantScope.BeginLifetimeScope($"{nameof(SecurityHealthCheckJob)}:Run:{Data.Tenant}:{Guid.NewGuid()}");

            var stickyHostnameContext = scope.Resolve<IStickyHostname>();
            stickyHostnameContext.Hostname = $"{Data.Tenant}&";

            var odinContext = BuildOdinContext(Data.Tenant);

            // Email health ride-along (docs/email-keys-plan.md "Verification hooks"):
            // DKIM pair proof against live DNS + public-key drift across WKD/DID.
            // Self-gates on activation; best-effort - never blocks the security check.
            // Collected here rather than only logged: a failing DKIM pair proof used to reach
            // nobody but the log, which meant mail could be silently unverifiable for a month.
            var mailAttention = new List<string>();
            try
            {
                var emailHealthVerifier = scope.Resolve<Odin.Services.Email.EmailHealthVerifier>();
                var emailHealth = await emailHealthVerifier.VerifyAsync(cancellationToken);
                foreach (var error in emailHealth.Errors)
                {
                    logger.LogError("{tenant} email health: {error}", Data.Tenant, error);
                }
                foreach (var warning in emailHealth.Warnings)
                {
                    logger.LogWarning("{tenant} email health: {warning}", Data.Tenant, warning);
                }

                // Errors only. Warnings are for the log: they describe things we could not
                // check, not things the owner must fix, and a report that cries wolf monthly
                // stops being read.
                mailAttention.AddRange(emailHealth.Errors);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "{tenant} email health check failed to run", Data.Tenant);
            }

            var recoveryInfo = await RunHealthCheck(scope, odinContext);
            if (null != recoveryInfo)
            {
                var cfg = scope.Resolve<TenantConfigService>();
                var settings = await cfg.GetTenantSettingsAsync();
                if (settings.SendMonthlySecurityHealthReport)
                {
                    var service = scope.Resolve<OwnerSecurityHealthService>();
                    // DNSSEC joins the needs-attention gate: non-null only when the
                    // user can act (stale DS, or a signed parent one DS away).
                    // Best-effort inside - a DNS hiccup neither blocks the report nor
                    // counts as attention.
                    var dnsHealthService = scope.Resolve<DnsHealthService>();
                    var dnssecAttention = await dnsHealthService.GetDnssecAttentionAsync(
                        Data.Tenant.AsciiDomain, cancellationToken);
                    // Broken mail DNS joins the same gate. Same best-effort contract.
                    mailAttention.AddRange(
                        await dnsHealthService.GetMailRecordAttentionAsync(Data.Tenant.AsciiDomain, cancellationToken));
                    var needsAttention =
                        await service.GetSecurityNeedsAttentionStatus(odinContext)
                        || dnssecAttention != null
                        || mailAttention.Count > 0;
                    if (needsAttention)
                    {
                        // notify the user of health check
                        var recoveryNotifier = scope.Resolve<RecoveryNotifier>();
                        await recoveryNotifier.NotifyUser(
                            Data.Tenant, recoveryInfo, odinContext, dnssecAttention, mailAttention);
                    }
                    else
                    {
                        logger.LogDebug("{tenant} -> Not sending security health report since no items need attention", Data.Tenant);
                    }
                }
                else
                {
                    logger.LogDebug("{tenant} has opt-ed out of monthly security health check", Data.Tenant);
                }
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, $"{nameof(SecurityHealthCheckJob)} Job failed to run");
            return JobExecutionResult.Fail();
        }

        return JobExecutionResult.Repeat(DateTimeOffset.UtcNow.AddDays(30));
    }

    public override string? CreateJobHash()
    {
        var text = JobType + Data.Tenant + (Data.Force ? Guid.NewGuid().ToString() : string.Empty);
        return SHA256.HashData(text.ToUtf8ByteArray()).ToBase64();
    }

    //

    public override string SerializeJobData()
    {
        return OdinSystemSerializer.Serialize(Data);
    }

    //

    public override void DeserializeJobData(string json)
    {
        Data = OdinSystemSerializer.DeserializeOrThrow<SecurityHealthCheckJobData>(json);
    }

    //

    private async Task<RecoveryInfo?> RunHealthCheck(ILifetimeScope lifetimeScope, IOdinContext odinContext)
    {
        var configService = lifetimeScope.Resolve<TenantConfigService>();
        var isConfigured = await configService.IsIdentityServerConfiguredAsync();
        if (!isConfigured)
        {
            logger.LogDebug("Running security health check for {tenant} but IdentityServer is not configured yet.", Data.Tenant);
            return null;
        }

        var driveManager = lifetimeScope.Resolve<IDriveManager>();
        var shardDrive = await driveManager.GetDriveAsync(RecoveryApp.ShardRecoveryDrive.Alias);
        if (null == shardDrive)
        {
            logger.LogDebug("{job} -> Sharding drive not yet configured (Tenant might need to upgrade)", nameof(SecurityHealthCheckJob));
            return null;
        }

        var service = lifetimeScope.Resolve<OwnerSecurityHealthService>();
        var result = await service.GetRecoveryInfo(live: true, odinContext);

        return result;
    }

    private IOdinContext BuildOdinContext(OdinId tenant)
    {
        var odinContext = new OdinContext
        {
            Tenant = tenant,
            AuthTokenCreated = null,
            Caller = new CallerContext(
                odinId: (OdinId)"system.domain",
                masterKey: null,
                securityLevel: SecurityGroupType.Owner,
                circleIds: null,
                tokenType: ClientTokenType.Other)
        };

        var targetDrive = RecoveryApp.ShardRecoveryDrive;
        var driveGrant = new DriveGrant()
        {
            DriveId = targetDrive.Alias,
            PermissionedDrive = new()
            {
                Drive = targetDrive,
                Permission = DrivePermission.Read
            },
            KeyStoreKeyEncryptedStorageKey = null
        };

        var permissionGroups = new Dictionary<string, PermissionGroup>()
        {
            {
                nameof(SecurityHealthCheckJob),
                new PermissionGroup(
                    new PermissionSet([PermissionKeys.UseTransitRead, PermissionKeys.ReadConnections]),
                    new List<DriveGrant>() { driveGrant }, null, null)
            }
        };

        odinContext.SetPermissionContext(new PermissionContext(permissionGroups, null, true));
        return odinContext;
    }
}