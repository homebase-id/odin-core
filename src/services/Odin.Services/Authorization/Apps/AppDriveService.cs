using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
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
        if (SystemAppConstants.IsOwnerConsole(appId))
        {
            throw new OdinSecurityException(refusal);
        }

        // Not wiped: it belongs to the app's permission context, which goes on using it
        var keyStoreKey = odinContext.PermissionsContext.GetKeyStoreKey();

        // One app's creations one at a time: each adds to the same registration, read and written whole, and the grant
        // is the only copy of a new drive's key, so a lost write would lose the key
        await using var appLock = await nodeLock.LockAsync(
            NodeLockKey.Create($"{nameof(AppDriveService)}:{tenantContext.HostOdinId}:{appId}"));

        // One transaction: a drive must never be written without the grant that holds its key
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
    /// The owner's catch-up: every drive an app created gets its master-key copy, from an app's grant:
    /// master key → the app's key store key → the drive's key on the grant → <c>MasterKeyEncryptedStorageKey</c>.
    /// Returns how many it made.
    /// </summary>
    /// <remarks>
    /// Run whenever the master key is present: as an owner session's context is built (OwnerAuthenticationService), and
    /// before an app is uninstalled (<see cref="EnsureOwnerKeyCopiesBeforeUninstallAsync"/>).  The owning app's grant is
    /// tried first, then any other app's, for a drive the owner moved before its copy was made.  A drive no grant opens
    /// is logged and left, never failing the owner's session; the next session tries again.
    /// </remarks>
    public async Task<int> EnsureOwnerKeyCopiesAsync(IOdinContext odinContext) => (await CatchUpAsync(odinContext)).Made;

    /// <summary>
    /// The catch-up before <paramref name="appId"/> is uninstalled, refusing the uninstall while a drive it doesn't own
    /// (its own go with it) still has its key only on the app's grant: deleting the app's key would strand the drive's.
    /// </summary>
    public async Task EnsureOwnerKeyCopiesBeforeUninstallAsync(Guid appId, IOdinContext odinContext)
    {
        var (_, stillWaiting, apps) = await CatchUpAsync(odinContext);
        var stranded = stillWaiting.FirstOrDefault(drive => drive.AppId != appId &&
                                                            KeyHolders(apps, drive).Select(h => (Guid)h.App.AppId).Distinct()
                                                                .SequenceEqual([appId]));
        if (stranded != null)
        {
            throw new OdinClientException(
                $"Drive {stranded.Id} has its key only on app {appId}'s grant, and its owner's copy could not be made; " +
                "uninstalling the app would lose the drive's key");
        }
    }

    private async Task<(int Made, List<StorageDrive> StillWaiting, List<AppRegistration> Apps)> CatchUpAsync(
        IOdinContext odinContext)
    {
        var masterKey = odinContext.Caller.GetMasterKey();

        var waiting = (await driveManager.GetDrivesAsync(PageOptions.All, odinContext)).Results
            .Where(d => d.AwaitsOwnerKeyCopy)
            .ToList();
        if (waiting.Count == 0)
        {
            return (0, waiting, []);
        }

        var apps = await appRegistrationService.GetAllAppRegistrationsInternalAsync();
        var stillWaiting = new List<StorageDrive>();
        foreach (var drive in waiting)
        {
            if (!await TryMakeCopyAsync(drive, apps, masterKey, odinContext))
            {
                stillWaiting.Add(drive);
            }
        }

        var made = waiting.Count - stillWaiting.Count;
        if (made > 0)
        {
            // An owner context cached in the race between a creation and its notification holds no key to these drives
            await odinContextCache.ResetAsync();
        }

        return (made, stillWaiting, apps);
    }

    /// <summary>Tries each grant that carries the drive's key until one opens it; false when none does.</summary>
    private async Task<bool> TryMakeCopyAsync(StorageDrive drive, List<AppRegistration> apps, SensitiveByteArray masterKey,
        IOdinContext odinContext)
    {
        foreach (var (app, grant) in KeyHolders(apps, drive))
        {
            try
            {
                using var keyStoreKey = app.AppKeyStore.MasterKeyEncryptedKeyStoreKey.DecryptKeyClone(masterKey);
                using var storageKey = grant.KeyStoreKeyEncryptedStorageKey.DecryptKeyClone(keyStoreKey);
                await driveManager.SetMasterKeyCopyAsync(drive.Id, storageKey, odinContext);
                logger.LogInformation("Made the master-key copy of drive {driveId} from app {appId}'s grant", drive.Id, app.AppId);
                return true;
            }
            catch (Exception e) when (e is OdinSecurityException or CryptographicException)
            {
                // A key that doesn't open what it should: left for a look, not for the owner's session to fail on
                logger.LogError(e, "Could not make the master-key copy of drive {driveId} from app {appId}'s grant", drive.Id,
                    app.AppId);
            }
        }

        logger.LogError("Drive {driveId} has no master-key copy of its key, and no app's grant opens it", drive.Id);
        return false;
    }

    /// <summary>The apps whose grant carries the drive's key, the owning app first.</summary>
    private static IEnumerable<(AppRegistration App, DriveGrant Grant)> KeyHolders(IEnumerable<AppRegistration> apps,
        StorageDrive drive) =>
        apps.Where(app => app.AppKeyStore?.MasterKeyEncryptedKeyStoreKey != null)
            .OrderByDescending(app => (Guid)app.AppId == drive.AppId)
            .Select(app => (App: app, Grant: app.AppKeyStore.DriveGrants?.FirstOrDefault(g =>
                g.DriveId == drive.Id && g.KeyStoreKeyEncryptedStorageKey != null)))
            .Where(holder => holder.Grant != null)
            .Select(holder => (holder.App, holder.Grant!));
}
