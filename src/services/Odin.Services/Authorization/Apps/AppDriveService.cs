using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Core.Storage.Concurrency;
using Odin.Core.Storage.Database.Identity;
using Odin.Services.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Util;
using Odin.Services.Apps.Platform;

namespace Odin.Services.Authorization.Apps;

#nullable enable

/// <summary>
/// Drives an app creates after install, without the owner console (#2248), and those the owner console creates acting as
/// a registered app (<see cref="CreateDriveAsOwnerAsync"/>).  The master key is needed for one thing only, the owner's
/// copy of the drive's key: on the app's own request the drive is written without it and the owner's next session makes
/// it; the owner acting as the app makes it at once.
/// </summary>
/// <remarks>
/// The keys: the server makes the drive's key and locks it with the app's key store key, which the app's own request
/// opens (client token half ⊕ server half → client key → key store key, <see cref="PermissionContext.GetKeyStoreKey"/>).
/// That copy is kept on the drive (<see cref="StorageDrive.AppKeyEncryptedStorageKey"/>), so no change to the app's
/// grant can lose it, and on the app's grant, which is how the app reaches the drive.  The owner can always reach it: the key store key is stored locked by the
/// master key (<see cref="KeyStore.MasterKeyEncryptedKeyStoreKey"/>), which is how <see cref="EnsureOwnerKeyCopiesAsync"/>
/// makes the master-key copy.
/// </remarks>
public class AppDriveService(
    DriveManager driveManager,
    AppRegistrationService appRegistrationService,
    IdentityDatabase db,
    OdinContextCache odinContextCache,
    INodeLock nodeLock,
    TenantContext tenantContext,
    ILogger<AppDriveService> logger)
{
    /// <summary>
    /// Creates a drive owned by the calling app, on the app's own grant with every permission
    /// (<see cref="DrivePermission.All"/>).  Its settings follow the owner console's rules; zero knowledge is refused.
    /// </summary>
    public async Task<StorageDrive> CreateDriveAsync(CreateDriveRequest request, IOdinContext odinContext)
    {
        OdinValidationUtils.AssertNotNull(request, nameof(request));
        // The owner console has its own route.  An owner drive is the System app's, and a client token can be minted
        // for System, so its token is refused too (CallingApp.Owns)
        const string refusal = "Only an app creates a drive here; the owner console uses drive management";
        var appId = CallingApp.Id(odinContext, refusal);
        if (OwnerConsoleApp.IsOwnerConsole(appId))
        {
            throw new OdinSecurityException(refusal);
        }

        // Not wiped: it belongs to the app's permission context, which goes on using it
        var keyStoreKey = odinContext.PermissionsContext.GetKeyStoreKey();

        // One app's creations one at a time, and none while it is uninstalled: each adds to the same registration, read
        // and written whole
        await using var appLock = await LockCreationsAsync(appId);
        return await CreateAsAppAsync(request, appId, keyStoreKey, odinContext);
    }

    /// <summary>
    /// The owner console creating a drive (drive management).  For a registered app's drive the owner acts as that app:
    /// the drive is made as the app's own request makes it (<see cref="CreateDriveAsync"/>), on the app's grant with every
    /// permission, and with the owner's copy of its key too, the master key being there.  Any other drive is made as the
    /// owner's: the owner console's own, one for an app not registered yet (its registration's request grants it) or
    /// revoked (which couldn't make it itself), and one the platform's tree gives an app, which an install makes and grants
    /// as the app's definition says.  A zero-knowledge drive has its own route (<c>ZeroKnowledgeKeyService</c>).  A core
    /// app's drive is made only with the sharing model the server defines for it
    /// (<see cref="DriveManager.AssertCoreAppDriveAsDefined"/>): not the Chat drive, which is Private.
    /// </summary>
    public async Task<StorageDrive> CreateDriveAsOwnerAsync(CreateDriveRequest request, IOdinContext odinContext)
    {
        OdinValidationUtils.AssertNotNull(request, nameof(request));
        DriveManager.AssertCoreAppDriveAsDefined(request);
        if (request.AppId is { } appId && request.TargetDrive?.Alias?.Value is { } driveId &&
            OwnerActsAsApp(appId, driveId, request.SharingModel))
        {
            await using var appLock = await LockCreationsAsync(appId);
            using var keyStoreKey = KeyStoreKeyToActAs(await appRegistrationService.GetAppRegistrationForKeysAsync(appId),
                odinContext.Caller.GetMasterKey());
            if (keyStoreKey != null)
            {
                return await CreateAsAppAsync(request, appId, keyStoreKey, odinContext);
            }
        }

        return await driveManager.CreateDriveAsync(request, odinContext);
    }

    /// <summary>
    /// The v22 → v23 upgrade: each Feed channel the owner console made before the owner acted as the app
    /// (<see cref="CreateDriveAsOwnerAsync"/>) goes on Feed's grant with every permission.  Only Feed's
    /// channels: Feed is registered when the identity is set up, so the owner console made every one of them for it.  Any
    /// other drive an app owns and holds no grant on may be one the owner meant it not to reach (made before the app
    /// registered, by an install that asked for less, moved to it, or its grant taken off).  A channel Feed holds any
    /// grant on is left as it is.
    /// </summary>
    public async Task GrantFeedItsChannelsAsync(IOdinContext odinContext, CancellationToken cancellationToken)
    {
        // Under Feed's lock: a creation adds to the same registration.  The lock before the transaction, as a creation
        // takes them, or the two could wait on each other
        await using var appLock = await LockCreationsAsync(FeedApp.AppId);
        await using var tx = await db.BeginStackedTransactionAsync(cancellationToken: cancellationToken);
        var (keyStoreKey, channels) = await UngrantedFeedChannelsAsync(odinContext);
        if (keyStoreKey == null || channels.Count == 0)
        {
            keyStoreKey?.Wipe();
            return;
        }

        try
        {
            foreach (var (channel, storageKey) in channels)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await appRegistrationService.AddCreatedDriveGrantAsync(FeedApp.AppId,
                    AllOn(channel, new SymmetricKeyEncryptedAes(keyStoreKey, storageKey)));
            }
        }
        finally
        {
            Wipe(keyStoreKey, channels);
        }

        // No new drive resets the cached contexts here, and Feed's sockets read their grants again
        await appRegistrationService.AppGrantsChangedAsync(FeedApp.AppId);
        tx.Commit();
        logger.LogInformation("Granted Feed its channel drive(s) {driveIds}", string.Join(", ", channels.Select(c => c.Channel.Id)));
    }

    /// <summary>The channels <see cref="GrantFeedItsChannelsAsync"/> grants.</summary>
    public async Task<List<StorageDrive>> FeedChannelsToGrantAsync(IOdinContext odinContext)
    {
        var (keyStoreKey, channels) = await UngrantedFeedChannelsAsync(odinContext);
        Wipe(keyStoreKey, channels);
        return channels.Select(c => c.Channel).ToList();
    }

    /// <summary>
    /// Feed's key store key and the channels Feed holds no grant on, each with its key; nothing when the owner can't act
    /// as Feed (<see cref="KeyStoreKeyToActAs"/>).  A channel whose key doesn't open with the master key is logged and left
    /// out: the step is optional, and one bad row mustn't hold back every step after it.  Unlike the owner's catch-up
    /// (<see cref="EnsureOwnerKeyCopiesAsync"/>), nothing tries again: a channel left out stays off Feed's grant until the
    /// owner adds it on the permission page.
    /// </summary>
    private async Task<(SensitiveByteArray? KeyStoreKey, List<(StorageDrive Channel, SensitiveByteArray StorageKey)> Channels)>
        UngrantedFeedChannelsAsync(IOdinContext odinContext)
    {
        var masterKey = odinContext.Caller.GetMasterKey();
        var feed = await appRegistrationService.GetAppRegistrationForKeysAsync(FeedApp.AppId);
        var held = (feed?.AppKeyStore?.DriveGrants ?? []).Select(g => g.DriveId).ToHashSet();
        var candidates = (await driveManager.GetDrivesAsync(SystemDriveConstants.ChannelDriveType, PageOptions.All, odinContext))
            .Results.Where(d => d.AppId == FeedApp.AppId && d.MasterKeyEncryptedStorageKey != null && !held.Contains(d.Id) &&
                                OwnerActsAsApp(d.AppId, d.Id, d.SharingModel))
            .ToList();
        if (candidates.Count == 0 || feed == null)
        {
            return (null, []);
        }

        var keyStoreKey = KeyStoreKeyToActAs(feed, masterKey);
        if (keyStoreKey == null)
        {
            return (null, []);
        }

        var storageKeys = new MasterKeyStorageKeySource(masterKey);
        var channels = new List<(StorageDrive, SensitiveByteArray)>();
        foreach (var channel in candidates)
        {
            try
            {
                channels.Add((channel, storageKeys.GetStorageKey(channel)));
            }
            catch (Exception e)
            {
                logger.LogError(e, "Feed channel drive {driveId}'s key doesn't open with the master key; not granting it to Feed",
                    channel.Id);
            }
        }

        return (keyStoreKey, channels);
    }

    private static void Wipe(SensitiveByteArray? keyStoreKey, List<(StorageDrive Channel, SensitiveByteArray StorageKey)> channels)
    {
        keyStoreKey?.Wipe();
        channels.ForEach(c => c.StorageKey.Wipe());
    }

    /// <summary>
    /// Whether the owner making <paramref name="driveId"/> for <paramref name="appId"/> acts as the app: not the owner
    /// console's drive, not zero knowledge (the server makes no key an app could hold), and not a drive the platform's
    /// tree gives any app, the app's own included, which an install makes and grants as its definition says.
    /// </summary>
    private static bool OwnerActsAsApp(Guid appId, Guid driveId, DriveSharingModel sharingModel) =>
        !OwnerConsoleApp.IsOwnerConsole(appId) && !sharingModel.IsZeroKnowledgeDrive() && !Reserved.IsPlatformDrive(driveId);

    /// <summary>
    /// The app's key store key, for the owner to act as the app: null for an app not registered or revoked, neither of
    /// which could make a drive itself, and for one whose key doesn't open with the master key (logged).
    /// </summary>
    private SensitiveByteArray? KeyStoreKeyToActAs(AppRegistration? app, SensitiveByteArray masterKey)
    {
        if (app?.AppKeyStore?.MasterKeyEncryptedKeyStoreKey == null || app.AppKeyStore.IsRevoked)
        {
            return null;
        }

        try
        {
            return app.AppKeyStore.MasterKeyEncryptedKeyStoreKey.DecryptKeyClone(masterKey);
        }
        catch (Exception e)
        {
            logger.LogError(e, "App {appId}'s key store key doesn't open with the master key; the owner doesn't act as it",
                app.AppId.Value);
            return null;
        }
    }

    /// <summary>The app's key store key, opened with the master key; null for an app not registered.</summary>
    private static SensitiveByteArray? KeyStoreKey(AppRegistration? app, SensitiveByteArray masterKey) =>
        app?.AppKeyStore?.MasterKeyEncryptedKeyStoreKey?.DecryptKeyClone(masterKey);

    /// <summary>The drive and the app's grant on it, in one transaction; the caller holds the app's lock.</summary>
    private async Task<StorageDrive> CreateAsAppAsync(CreateDriveRequest request, Guid appId, SensitiveByteArray keyStoreKey,
        IOdinContext odinContext)
    {
        await using var tx = await db.BeginStackedTransactionAsync();
        var (drive, appKeyCopy) = await driveManager.CreateDriveLockedByAppAsync(request, appId, keyStoreKey, odinContext);
        await appRegistrationService.AddCreatedDriveGrantAsync(appId, AllOn(drive, appKeyCopy));
        tx.Commit();

        return drive;
    }

    private static DriveGrant AllOn(StorageDrive drive, SymmetricKeyEncryptedAes appKeyCopy) => new()
    {
        DriveId = drive.Id,
        KeyStoreKeyEncryptedStorageKey = appKeyCopy,
        PermissionedDrive = new PermissionedDrive { Drive = drive.TargetDriveInfo, Permission = DrivePermission.All }
    };


    /// <summary>
    /// <see cref="AppRegistrationService.RestoreOwnDriveGrantsAsync"/> for the calling app and its definition (a
    /// pre-installed or core app's; any other app gets nothing).  Clients call it at every start, so the lock is taken
    /// only when there is something to widen, and what to widen is read again under it.
    /// </summary>
    public async Task<RestoreDriveGrantsResult> RestoreGrantsAsync(IOdinContext odinContext)
    {
        var appId = CallingApp.Id(odinContext, "Only an app restores its own drive grants");
        var declared = Reserved.DeclaredGrants(appId);
        if (declared.Count == 0)
        {
            return new RestoreDriveGrantsResult();
        }

        var preview = await appRegistrationService.RestoreOwnDriveGrantsAsync(appId, declared, writes: false);
        if (preview.Widened.Count == 0)
        {
            return preview;
        }

        await using var appLock = await LockCreationsAsync(appId);
        return await appRegistrationService.RestoreOwnDriveGrantsAsync(appId, declared, writes: true);
    }

    /// <summary>
    /// The calling app gives up its grants on <paramref name="driveIds"/> (<see cref="AppRegistrationService.DropOwnDriveGrantsAsync"/>),
    /// under its lock: a creation adds to the same registration, read and written whole.
    /// </summary>
    public async Task DropGrantsAsync(IReadOnlyCollection<Guid> driveIds, IOdinContext odinContext)
    {
        var appId = CallingApp.Id(odinContext, "Only an app gives up its own drive grants");
        await using var appLock = await LockCreationsAsync(appId);
        await appRegistrationService.DropOwnDriveGrantsAsync(appId, driveIds);
    }

    /// <summary>
    /// Holds the app's drive creations off while it is uninstalled: a drive made after the uninstall has listed the app's
    /// drives would be left behind with its key locked by a key store key that no longer exists.
    /// </summary>
    public Task<IAsyncDisposable> LockCreationsAsync(Guid appId) => nodeLock.LockAsync(CreationLockKey(appId));

    private NodeLockKey CreationLockKey(Guid appId) =>
        NodeLockKey.Create($"{nameof(AppDriveService)}:{tenantContext.HostOdinId}:{appId}");

    /// <summary>
    /// The owner's catch-up: every drive an app created gets its master-key copy: master key → the owning app's key
    /// store key (<see cref="KeyStore.MasterKeyEncryptedKeyStoreKey"/>) → the drive's key
    /// (<see cref="StorageDrive.AppKeyEncryptedStorageKey"/>) → <c>MasterKeyEncryptedStorageKey</c>.  Returns how many
    /// it made.
    /// </summary>
    /// <remarks>
    /// Run whenever the master key is present: as an owner session's context is built (OwnerAuthenticationService), and
    /// before an app is uninstalled (<see cref="AppUninstallService"/>).  A drive whose copy can't be made is logged and
    /// left; the next session tries again.
    /// </remarks>
    public async Task<int> EnsureOwnerKeyCopiesAsync(IOdinContext odinContext)
    {
        var masterKey = odinContext.Caller.GetMasterKey();

        var waiting = (await driveManager.GetDrivesAsync(PageOptions.All, odinContext)).Results
            .Where(d => d.AwaitsOwnerKeyCopy)
            .ToList();
        if (waiting.Count == 0)
        {
            return 0;
        }

        var made = 0;
        foreach (var drive in waiting)
        {
            var app = await appRegistrationService.GetAppRegistrationForKeysAsync(drive.AppId);
            if (app?.AppKeyStore?.MasterKeyEncryptedKeyStoreKey == null || drive.AppKeyEncryptedStorageKey == null)
            {
                logger.LogError("Drive {driveId} has no master-key copy of its key, and its app {appId} holds none either",
                    drive.Id, drive.AppId);
                continue;
            }

            try
            {
                using var keyStoreKey = KeyStoreKey(app, masterKey)!;
                using var storageKey = drive.AppKeyEncryptedStorageKey.DecryptKeyClone(keyStoreKey);
                if (await driveManager.SetMasterKeyCopyAsync(drive.Id, storageKey, odinContext))
                {
                    made++;
                    logger.LogInformation("Made the master-key copy of drive {driveId}, created by app {appId}", drive.Id,
                        drive.AppId);
                }
            }
            catch (Exception e)
            {
                // A key that doesn't open what it should, or a drive deleted meanwhile: left for a look, and for the
                // next session, not for the owner's session or an uninstall to fail on
                logger.LogError(e, "Could not make the master-key copy of drive {driveId}", drive.Id);
            }
        }

        if (made > 0)
        {
            // An owner context cached in the race between a creation and its notification holds no key to these drives
            await odinContextCache.ResetAsync();
        }

        return made;
    }
}
