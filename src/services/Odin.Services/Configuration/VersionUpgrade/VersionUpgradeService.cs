using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core.Cryptography.Crypto;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Storage.Database.Identity;
using Odin.Services.Authentication.Owner;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Configuration.VersionUpgrade.Version0tov1;
using Odin.Services.Configuration.VersionUpgrade.Version1tov2;
using Odin.Services.Configuration.VersionUpgrade.Version2tov3;
using Odin.Services.Configuration.VersionUpgrade.Version3tov4;
using Odin.Services.Configuration.VersionUpgrade.Version4tov5;
using Odin.Services.Configuration.VersionUpgrade.Version5tov6;
using Odin.Services.Configuration.VersionUpgrade.Version6tov7;
using Odin.Services.Configuration.VersionUpgrade.Version7tov8;
using Odin.Services.Configuration.VersionUpgrade.Version8tov9;
using Odin.Services.Configuration.VersionUpgrade.Version9tov10;
using Odin.Services.Configuration.VersionUpgrade.Version10tov11;
using Odin.Services.Configuration.VersionUpgrade.Version11tov12;
using Odin.Services.Configuration.VersionUpgrade.Version12tov13;
using Odin.Services.Configuration.VersionUpgrade.Version13tov14;
using Odin.Services.Configuration.VersionUpgrade.Version14tov15;
using Odin.Services.Configuration.VersionUpgrade.Version15tov16;
using Odin.Services.Configuration.VersionUpgrade.Version16tov17;
using Odin.Services.Configuration.VersionUpgrade.Version17tov18;
using Odin.Services.Configuration.VersionUpgrade.Version18tov19;
using Odin.Services.Configuration.VersionUpgrade.Version19tov20;
using Odin.Services.Configuration.VersionUpgrade.Version20tov21;
using Odin.Services.Configuration.VersionUpgrade.Version21tov22;
using Odin.Services.Configuration.VersionUpgrade.Version22tov23;
using Odin.Services.Configuration.VersionUpgrade.Version23tov24;
using Odin.Services.Configuration.VersionUpgrade.Version25tov26;
using Odin.Services.Membership.Connections;
using Odin.Services.Apps.Platform;

namespace Odin.Services.Configuration.VersionUpgrade;

public class VersionUpgradeService(
    TenantContext tenantContext,
    TenantConfigService tenantConfigService,
    V0ToV1VersionMigrationService v1,
    V1ToV2VersionMigrationService v2,
    V2ToV3VersionMigrationService v3,
    V3ToV4VersionMigrationService v4,
    V4ToV5VersionMigrationService v5,
    V5ToV6VersionMigrationService v6,
    V6ToV7VersionMigrationService v7,
    V7ToV8VersionMigrationService v8,
    V8ToV9VersionMigrationService v9,
    V9ToV10VersionMigrationService v10,
    V10ToV11VersionMigrationService v11,
    V11ToV12VersionMigrationService v12,
    V12ToV13VersionMigrationService v13,
    V13ToV14VersionMigrationService v14,
    V14ToV15VersionMigrationService v15,
    V15ToV16VersionMigrationService v16,
    V16ToV17VersionMigrationService v17,
    V17ToV18VersionMigrationService v18,
    V18ToV19VersionMigrationService v19,
    V19ToV20VersionMigrationService v20,
    V20ToV21VersionMigrationService v21,
    V21ToV22VersionMigrationService v22,
    V22ToV23VersionMigrationService v23,
    V23ToV24VersionMigrationService v24,
    V25ToV26VersionMigrationService v26,
    IdentityDatabase db,
    OwnerAuthenticationService authService,
    CircleNetworkService circleNetworkService,
    ILogger<VersionUpgradeService> logger,
    VersionUpgradeRunState runState)
{

    // Prefix on every log line emitted by the upgrade flow so it can be traced through the log.
    private const string LogTag = nameof(VersionUpgradeService) + ":";

    /// <summary>
    /// How long one phase may run before it is treated as hung.
    /// </summary>
    /// <remarks>
    /// A hung phase used to be invisible: the run stopped mid-way with no error, the outer catch never
    /// fired, so no failure was recorded and the scheduler kept reporting "previously failed build
    /// version: none".  The job stays queued under its unique hash, every later attempt gets "already
    /// exists", and the tenant sits below the release version forever -- answering 503 to every owner
    /// endpoint.  Silence is the worst outcome here, so a phase that stops making progress is turned
    /// into a real failure that names itself.  Generous on purpose: an upgrade over a large identity is
    /// slow, and a false trip costs a retry.
    /// </remarks>
    private static readonly TimeSpan PhaseTimeout = TimeSpan.FromMinutes(20);

    /// <summary>As <see cref="RunPhaseAsync"/>, with the work in a stacked transaction of its own.</summary>
    private Task RunPhaseInTransactionAsync(string phase, Func<CancellationToken, Task> work,
        CancellationToken cancellationToken) =>
        RunPhaseAsync(phase, async ct =>
        {
            await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
            await work(ct);
            tx.Commit();
        }, cancellationToken);

    /// <summary>
    /// Runs one phase of the upgrade, saying when it starts, when it ends, and how long it took.
    /// </summary>
    /// <remarks>
    /// Every phase logs a start and a matching finish, so a phase that never finishes is visible as the
    /// last unmatched start rather than as an absence.  A failure is logged with the phase name before
    /// it is rethrown -- the outer handler records the failed version, but only the name says where.
    /// </remarks>
    private async Task RunPhaseAsync(string phase, Func<CancellationToken, Task> work,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        logger.LogInformation(LogTag + " phase '{phase}' starting", phase);

        // Raced against a timer rather than driven by a cancellation token.  The work here does not
        // take one -- EnsureSystemDrivesExist has no CancellationToken parameter, and neither do the
        // notification handlers it fans out to -- so cancelling a token would be ignored and the hang
        // would stay invisible.  Watching from outside is the only way to see it.
        var workTask = work(cancellationToken);
        var completed = await Task.WhenAny(workTask, Task.Delay(PhaseTimeout, cancellationToken));

        if (completed != workTask)
        {
            // The phase is still running and cannot be stopped; it is abandoned, not cancelled. Say so,
            // and make sure a later crash in it is not swallowed as an unobserved task exception.
            _ = workTask.ContinueWith(
                t => logger.LogError(t.Exception,
                    LogTag + " abandoned phase '{phase}' later faulted", phase),
                TaskContinuationOptions.OnlyOnFaulted);

            logger.LogError(
                LogTag + " phase '{phase}' made no progress for {timeout} and was abandoned. It is still " +
                "running and cannot be interrupted. Everything before this phase committed; nothing after " +
                "it ran. The last log line from this phase names where it stopped.",
                phase, PhaseTimeout);

            throw new OdinSystemException($"Version upgrade phase '{phase}' timed out after {PhaseTimeout}");
        }

        try
        {
            await workTask;
            logger.LogInformation(LogTag + " phase '{phase}' finished in {elapsed}ms", phase, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, LogTag + " phase '{phase}' failed after {elapsed}ms", phase, sw.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task UpgradeAsync(VersionUpgradeJobData data, CancellationToken cancellationToken)
    {
        logger.LogInformation(LogTag + " Running Version Upgrade Process for {tenant}", data.Tenant);

        var tokenBytes = AesCbc.Decrypt(data.EncryptedToken, tenantContext.TemporalEncryptionKey, data.Iv);
        var token = ClientAuthenticationToken.FromPortableBytes(tokenBytes);

        var odinContext = new OdinContext
        {
            Tenant = default,
            AuthTokenCreated = null,
            Caller = null
        };

        var clientContext = new OdinClientContext
        {
            CorsHostName = null,
            AccessRegistrationId = null,
            DevicePushNotificationKey = null,
            ClientIdOrDomain = null
        };

        await authService.UpdateOdinContextAsync(token, clientContext, odinContext);

        var currentVersion = (await tenantConfigService.GetVersionInfoAsync()).DataVersionNumber;

        try
        {
            // Bring all connected identities up to the current master-key store-key encryption scheme,
            // and backfill the write-only Peer Key Store keypair, before running any migration.
            // Migrations that re-grant circles dereference the MasterKeyEncryptedKeyStoreKey, which is
            // null on grants established without the owner's master key; upgrading up front lets the
            // version ladder assume that invariant. The keypair backfill is piggybacked on the same
            // pass since it needs the same decrypted key store key.
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            await RunPhaseAsync("master-key-encryption-pre-pass", async ct =>
            {
                await using var encTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                runState.SetRunning(true);
                var (upgraded, skipped, keyPairsProvisioned) =
                    await circleNetworkService.UpgradeMasterKeyStoreKeyEncryptionForConnectedIdentitiesAsync(odinContext, ct);
                encTx.Commit();
                logger.LogInformation(
                    LogTag + " Master key encryption pre-pass complete: {upgraded} upgraded, {skipped} skipped, {keyPairsProvisioned} write-only keypairs provisioned",
                    upgraded, skipped, keyPairsProvisioned);
            }, cancellationToken);

            // Before the deposit drain below, because the owner can finish a pending enrollment outright --
            // the master key sources any drive's storage key, so there is no app to wait for and no
            // deposit stage. Ordered first anyway, so that anything which did land as a deposit is still
            // converted by the pass that follows rather than waiting for the next upgrade.
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            await RunPhaseAsync("pending-enrollment-pre-pass", async ct =>
            {
                await using var enrollTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                runState.SetRunning(true);
                var (connectionsProcessed, enrollmentsCompleted) =
                    await circleNetworkService.ProcessPendingEnrollmentsForAppAsync(odinContext);
                enrollTx.Commit();
                logger.LogInformation(
                    LogTag + " Pending enrollment pre-pass complete: {enrollmentsCompleted} enrollment(s) completed across {connectionsProcessed} connection(s)",
                    enrollmentsCompleted, connectionsProcessed);
            }, cancellationToken);

            // Straight after the pre-pass, and for the same reason: the owner is here with the master key
            // and we have just made every reachable connection's Peer Key reachable. Deposited grants
            // otherwise wait on the contact calling in or the owner touching that one connection, so a
            // dormant contact can stay pending indefinitely -- and every migration below would have to
            // cope with grants existing in two shapes. Draining here means the ladder sees one.
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            await RunPhaseAsync("deposited-grant-conversion-pre-pass", async ct =>
            {
                await using var depositTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                runState.SetRunning(true);
                var (connectionsDrained, grantsConverted) =
                    await circleNetworkService.ConvertDepositedGrantsForConnectedIdentitiesAsync(odinContext, ct);
                depositTx.Commit();
                logger.LogInformation(
                    LogTag + " Deposited grant conversion pre-pass complete: {grantsConverted} grant(s) converted across {connectionsDrained} connection(s)",
                    grantsConverted, connectionsDrained);
            }, cancellationToken);

            // Ensure every system drive exists before running any migration. EnsureSystemDrivesExist is
            // idempotent and version-independent, so a single up-front pass lets the version ladder assume
            // the invariant — migrations that grant a (possibly newly-introduced) system drive no longer
            // each need to create it first. New drives are added by appending to EnsureSystemDrivesExist, in a
            // release with a step of any level: they are made once the owner's login runs the upgrade (DataUpgradeLevels).
            // Except the browser-made ones (PlatformApps.BrowserMadeDrives), which the server can't create
            // and the owner's browser does at a password login: a migration must not assume those exist.
            // Nor the drives of an app the owner uninstalled (#2138, UninstalledApps), which the pre-pass skips:
            // a step that touches an app's drive, circle or grants skips the apps without their drives
            // (Provisioner.AppsWithoutTheirDrivesAsync), both kinds.
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            // Creating a drive here is not passive: it publishes DriveDefinitionAddedNotification, whose
            // handlers re-mint circle grants for every existing member. On an identity that has never had
            // one of these drives, that work runs for the first time inside this phase.
            await RunPhaseAsync("ensure-system-drives", async ct =>
            {
                await using var drivesTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                runState.SetRunning(true);
                logger.LogDebug(LogTag + " Ensuring system drives exist on identity: [{identity}]", odinContext.Tenant);
                await tenantConfigService.EnsureSystemDrivesExist(odinContext);
                drivesTx.Commit();
            }, cancellationToken);

            if (currentVersion == 0)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v1.UpgradeAsync(odinContext, cancellationToken);

                await v1.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 1)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v2.UpgradeAsync(odinContext, cancellationToken);

                await v2.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 2)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v3.UpgradeAsync(odinContext, cancellationToken);

                await v3.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 3)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v4.UpgradeAsync(odinContext, cancellationToken);

                await v4.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;
             
                tx.Commit();
                
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            if (data.TestMode)
            {
                // this is used for unit testing. code smell but I cannot think of another wa 
                throw new Exception("Forced VersionUpgrade Failure for automated tests");
            }

            if (currentVersion == 4)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v5.UpgradeAsync(odinContext, cancellationToken);

                await v5.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            if (currentVersion == 5)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v6.UpgradeAsync(odinContext, cancellationToken);

                await v6.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 6)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v7.UpgradeAsync(odinContext, cancellationToken);

                await v7.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 7)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v8.UpgradeAsync(odinContext, cancellationToken);

                await v8.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 8)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v9.UpgradeAsync(odinContext, cancellationToken);

                await v9.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 9)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v10.UpgradeAsync(odinContext, cancellationToken);

                await v10.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 10)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v11.UpgradeAsync(odinContext, cancellationToken);

                await v11.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 11)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v12.UpgradeAsync(odinContext, cancellationToken);

                await v12.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 12)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v13.UpgradeAsync(odinContext, cancellationToken);

                await v13.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 13)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v14.UpgradeAsync(odinContext, cancellationToken);

                await v14.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            if (currentVersion == 14)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v15.UpgradeAsync(odinContext, cancellationToken);

                await v15.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            if (currentVersion == 15)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v16.UpgradeAsync(odinContext, cancellationToken);

                await v16.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            if (currentVersion == 16)
            {
                await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await v17.UpgradeAsync(odinContext, cancellationToken);

                await v17.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                tx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            if (currentVersion == 17)
            {
                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                // Three phases rather than one, and a transaction each rather than one covering the lot.
                // The passes are independent -- Moments is decided by the review stamp, Chat by being
                // connected at all, Recovery by holding a shard -- and each is additive and re-runnable,
                // so two that landed do not have to be rolled back to retry the third. Separate phases
                // also mean the phase name in the log says which population was being moved when
                // something stalled, which one phase covering all three could not.
                //
                // Placed here, after ensure-system-drives and well after v13->v14 ran
                // Provisioner.EnsureAllAsync, so the built-in circles these fill already exist.
                //
                // The stored circles are brought in line with the tree first: the Recovery pass refuses a
                // circle whose stored GrantOn is not Review, and existing identities still store None.
                await RunPhaseAsync("v17->v18 apply-tree-circle-definitions", async ct =>
                {
                    await using var treeTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                    await v18.ApplyTreeCircleDefinitionsAsync(odinContext, ct);
                    treeTx.Commit();
                }, cancellationToken);

                await RunPhaseAsync("v17->v18 moments-reviewed-backfill", async ct =>
                {
                    await using var momentsTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                    await v18.EnrollReviewedContactsInMomentsAsync(odinContext, ct);
                    momentsTx.Commit();
                }, cancellationToken);

                await RunPhaseAsync("v17->v18 chat-ambient-backfill", async ct =>
                {
                    await using var chatTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                    await v18.EnrollConnectedContactsInChatAsync(odinContext, ct);
                    chatTx.Commit();
                }, cancellationToken);

                await RunPhaseAsync("v17->v18 recovery-shard-holder-backfill", async ct =>
                {
                    await using var recoveryTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                    await v18.EnrollShardHoldersInRecoveryAsync(odinContext, ct);
                    recoveryTx.Commit();
                }, cancellationToken);

                await using var versionTx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                await v18.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                versionTx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 18)
            {
                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                // Circles only: drive owners and addresses are filled by the Drives NOT NULL table
                // migration (#1901) at startup, before any sign-in.
                //
                // Placed last, after the built-in provisioning earlier versions run: a circle created by
                // provisioning already names its app, and stamping before it ran would leave the ones it
                // creates afterwards ownerless.
                await RunPhaseAsync("v18->v19 stamp-owner-console-circles", async ct =>
                {
                    await using var circlesTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                    await v19.StampOwnerConsoleCirclesAsync(odinContext, ct);
                    circlesTx.Commit();
                }, cancellationToken);

                await using var ownershipTx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                await v19.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                ownershipTx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 19)
            {
                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await RunPhaseAsync("v19->v20 requeue-stale-deposits", async ct =>
                {
                    List<OdinId> requeued;
                    await using (var depositsTx = await db.BeginStackedTransactionAsync(cancellationToken: ct))
                    {
                        requeued = await v20.RequeueStaleDepositsAsync(odinContext, ct);
                        depositsTx.Commit();
                    }

                    // After the commit: announcing work a rollback would erase is worse than announcing it late.
                    foreach (var odinId in requeued)
                    {
                        await circleNetworkService.PublishPendingEnrollmentNotificationsAsync(odinId, alreadyQueued: [], odinContext);
                    }
                }, cancellationToken);

                await RunPhaseAsync("v19->v20 builtin-circle-read-grants", async ct =>
                {
                    await using var grantsTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                    await v20.GrantReadToPlatformCirclesAsync(odinContext, ct);
                    grantsTx.Commit();
                }, cancellationToken);

                await RunPhaseAsync("v19->v20 delete-system-circles", async ct =>
                {
                    await using var circlesTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                    await v20.DeleteSystemCirclesAsync(odinContext, ct);
                    circlesTx.Commit();
                }, cancellationToken);

                await using var versionTx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                await v20.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                versionTx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 20)
            {
                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await RunPhaseAsync("v20->v21 reset-friends-drive-grants", async ct =>
                {
                    await using var friendsTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                    await v21.ResetFriendsDriveGrantsAsync(odinContext, ct);
                    friendsTx.Commit();
                }, cancellationToken);

                await RunPhaseAsync("v20->v21 delete-empty-retired-circles", async ct =>
                {
                    await using var circlesTx = await db.BeginStackedTransactionAsync(cancellationToken: ct);
                    await v21.DeleteEmptyRetiredCirclesAsync(odinContext, ct);
                    circlesTx.Commit();
                }, cancellationToken);

                await using var versionTx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                await v21.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                versionTx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            // A new step's level, when it isn't Required, goes in DataUpgradeLevels
            if (currentVersion == 21)
            {
                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                // Seven independent phases, each its own transaction so a retry resumes past what committed
                await RunPhaseInTransactionAsync("v21->v22 store-webdrop-block-enumeration",
                    ct => v22.StoreWebDropBlockEnumerationAsync(odinContext, ct), cancellationToken);
                await RunPhaseInTransactionAsync("v21->v22 adopt-installed-filesync-photos",
                    ct => v22.AdoptInstalledFilesyncAndPhotosAsync(odinContext, ct), cancellationToken);
                await RunPhaseInTransactionAsync("v21->v22 contact-drive-read-only",
                    ct => v22.LockContactDriveToReadAsync(odinContext, ct), cancellationToken);
                await RunPhaseInTransactionAsync("v21->v22 grant-feed-circle-read-on-channel-drives",
                    ct => v22.GrantFeedCircleReadOnChannelDrivesAsync(odinContext, ct), cancellationToken);
                await RunPhaseInTransactionAsync("v21->v22 enable-cdn-on-public-channel-drives",
                    ct => v22.EnableCdnOnPublicChannelDrivesAsync(odinContext, ct), cancellationToken);
                await RunPhaseInTransactionAsync("v21->v22 give-lists-drive-to-chat",
                    ct => v22.GiveListsDriveToChatAsync(odinContext, ct), cancellationToken);
                await RunPhaseInTransactionAsync("v21->v22 add-chat-and-photos-circle-grants",
                    ct => v22.AddChatAndPhotosCircleGrantsAsync(odinContext, ct), cancellationToken);

                await using var versionTx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                await v22.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                versionTx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 22)
            {
                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                // Its own transaction, under Feed's creation lock
                await RunPhaseAsync("v22->v23 grant-feed-its-channels",
                    ct => v23.GrantFeedItsChannelsAsync(odinContext, ct), cancellationToken);

                await using var versionTx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                await v23.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                versionTx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 23)
            {
                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                // Under each app's creation lock, which is taken before any transaction
                await RunPhaseAsync("v23->v24 grant-what-definitions-declare",
                    ct => v24.GrantWhatDefinitionsDeclareAsync(odinContext, ct), cancellationToken);

                // After the grants: a circle moves only onto what Contacts holds, which the grants may have just given it
                await RunPhaseAsync("v23->v24 move-chats-circles-to-contacts",
                    ct => v24.MoveChatsCirclesToContactsAsync(odinContext, ct), cancellationToken);

                await using var versionTx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                await v24.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                versionTx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 24)
            {
                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                // v24's move again, without its grants: on an identity that ran v24, those would give back what the owner
                // has taken off an app since.  A no-op straight after v24
                await RunPhaseAsync("v24->v25 move-chats-circles-to-contacts",
                    ct => v24.MoveChatsCirclesToContactsAsync(odinContext, ct), cancellationToken);

                await using var versionTx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                await v24.LogChatsCirclesLeftAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                versionTx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (currentVersion == 25)
            {
                runState.SetRunning(true);
                logger.LogInformation(LogTag + " Upgrading from v{currentVersion}", currentVersion);

                await RunPhaseAsync("v25->v26 require-filesync-payload-hashes",
                    ct => v26.RequireFilesyncPayloadHashesAsync(odinContext, ct), cancellationToken);

                await using var versionTx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);

                await v26.ValidateUpgradeAsync(odinContext, cancellationToken);

                currentVersion = (await tenantConfigService.IncrementVersionAsync()).DataVersionNumber;

                versionTx.Commit();
                logger.LogInformation(LogTag + " Upgrading to v{currentVersion} successful", currentVersion);
            }

            // do this after each version upgrade
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            // Yey! we made it
            await tenantConfigService.DeleteFailureInfo();

            // ...
        }
        catch (Exception ex)
        {
            await tenantConfigService.SetVersionFailureInfoAsync(currentVersion + 1);
            logger.LogError(ex, LogTag + " Upgrading from v{currentVersion} failed. Release Info: {releaseInfo}. " +
                                "Recorded failed version {failedVersion} so the next attempt reports it rather than " +
                                "starting from silence.", currentVersion, Version.VersionText, currentVersion + 1);
        }
        finally
        {
            runState.SetRunning(false);
        }
    }

    public bool IsRunning()
    {
        return runState.IsRunning;
    }
}