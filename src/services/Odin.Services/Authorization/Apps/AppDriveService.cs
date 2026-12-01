using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Storage.Database.Identity;
using Odin.Services.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Util;

namespace Odin.Services.Authorization.Apps;

#nullable enable

/// <summary>
/// Drives an app creates after install, without the owner console (#2248).  The master key is needed for one thing only,
/// the owner's copy of the drive's key, so the drive is written without it and the owner's next session makes it.
/// </summary>
/// <remarks>
/// The keys: the server makes the drive's key and locks it with the app's key store key, which the app's own request
/// opens (client token half ⊕ server half → client key → key store key, <see cref="PermissionContext.GetKeyStoreKey"/>),
/// and that copy goes on the app's grant.  The owner can always reach it: the key store key is stored locked by the
/// master key (<see cref="KeyStore.MasterKeyEncryptedKeyStoreKey"/>), which is how <see cref="EnsureOwnerKeyCopiesAsync"/>
/// makes the master-key copy.
/// </remarks>
public class AppDriveService(
    DriveManager driveManager,
    AppRegistrationService appRegistrationService,
    IdentityDatabase db,
    OdinContextCache odinContextCache,
    ILogger<AppDriveService> logger)
{
    /// <summary>
    /// Creates a drive owned by the calling app, on the app's own grant with every permission
    /// (<see cref="DrivePermission.All"/>).  Its settings follow the owner console's rules; zero knowledge is refused.
    /// </summary>
    public async Task<StorageDrive> CreateDriveAsync(CreateDriveRequest request, IOdinContext odinContext)
    {
        OdinValidationUtils.AssertNotNull(request, nameof(request));
        odinContext.Caller.AssertCallerIsOwner();

        // The owner console has its own route.  An owner drive is the System app's, and a client token can be minted
        // for System, so its token is refused here as CircleMembershipService refuses it on owner circles.
        var appId = odinContext.Caller.OdinClientContext?.AppId?.Value;
        if (appId == null || SystemAppConstants.IsOwnerConsole(appId))
        {
            throw new OdinSecurityException("Only an app creates a drive here; the owner console uses drive management");
        }

        // Not wiped: it belongs to the app's permission context, which goes on using it
        var keyStoreKey = odinContext.PermissionsContext.GetKeyStoreKey();

        // One transaction: the grant holds the only copy of the drive's key until the owner is next present, so a drive
        // must never be written without it
        await using var tx = await db.BeginStackedTransactionAsync();
        var (drive, appKeyCopy) = await driveManager.CreateDriveLockedByAppAsync(request, appId.Value, keyStoreKey, odinContext);
        await appRegistrationService.AddCreatedDriveGrantAsync(appId.Value, new DriveGrant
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
    /// The owner's catch-up: every drive an app created gets its master-key copy, from the app's grant:
    /// master key → the app's key store key → the drive's key on the grant → <c>MasterKeyEncryptedStorageKey</c>.
    /// Returns how many it made.
    /// </summary>
    /// <remarks>
    /// Run whenever the master key is present: as an owner session's context is built (OwnerAuthenticationService), and
    /// before an app is uninstalled (<see cref="AppUninstallService"/>), so deleting the app's key never strands a
    /// drive's.  The owning app's grant is tried first, then any other app's, for a drive the owner moved before its copy
    /// was made.  A drive no grant opens is logged and left; the next session tries again.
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

        var apps = await appRegistrationService.GetAllAppRegistrationsInternalAsync();
        var made = 0;
        foreach (var drive in waiting)
        {
            var source = apps
                .OrderByDescending(app => (Guid)app.AppId == drive.AppId)
                .Select(app => (KeyStore: app.AppKeyStore,
                    Grant: app.AppKeyStore?.DriveGrants?.FirstOrDefault(g => g.DriveId == drive.Id && g.KeyStoreKeyEncryptedStorageKey != null)))
                .FirstOrDefault(s => s.Grant != null && s.KeyStore?.MasterKeyEncryptedKeyStoreKey != null);

            if (source.Grant == null)
            {
                logger.LogError("Drive {driveId} has no master-key copy of its key, and no app's grant carries it", drive.Id);
                continue;
            }

            try
            {
                using var keyStoreKey = source.KeyStore!.MasterKeyEncryptedKeyStoreKey.DecryptKeyClone(masterKey);
                using var storageKey = source.Grant.KeyStoreKeyEncryptedStorageKey.DecryptKeyClone(keyStoreKey);
                if (await driveManager.SetMasterKeyCopyAsync(drive.Id, storageKey, odinContext))
                {
                    made++;
                    logger.LogInformation("Made the master-key copy of drive {driveId}, created by app {appId}", drive.Id, drive.AppId);
                }
            }
            catch (OdinSecurityException e)
            {
                // A key that doesn't open what it should: left for a look, not for the owner's session to fail on
                logger.LogError(e, "Could not make the master-key copy of drive {driveId} from its app's grant", drive.Id);
            }
        }

        if (made > 0)
        {
            // Every cached context built before holds no key to these drives
            await odinContextCache.ResetAsync();
        }

        return made;
    }
}
