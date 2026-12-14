using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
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
/// Drives an app creates after install, without the owner console (#2248).  The master key is needed for one thing only,
/// the owner's copy of the drive's key, so the drive is written without it and the owner's next session makes it.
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

        // One transaction: the drive and the app's grant on it
        await using var tx = await db.BeginStackedTransactionAsync();
        var (drive, appKeyCopy) = await driveManager.CreateDriveLockedByAppAsync(request, appId, keyStoreKey, odinContext);
        await appRegistrationService.AddCreatedDriveGrantAsync(appId, new DriveGrant
        {
            DriveId = drive.Id,
            KeyStoreKeyEncryptedStorageKey = appKeyCopy,
            PermissionedDrive = new PermissionedDrive
            {
                Drive = drive.TargetDriveInfo,
                Permission = DrivePermission.All
            }
        });
        tx.Commit();

        return drive;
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
                using var keyStoreKey = app.AppKeyStore.MasterKeyEncryptedKeyStoreKey.DecryptKeyClone(masterKey);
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
