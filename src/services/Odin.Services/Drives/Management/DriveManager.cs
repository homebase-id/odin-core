using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Cryptography.Crypto;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage.Cache;
using Odin.Core.Storage.Database.Identity.Connection;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.Apps;
using Odin.Services.Base;
using Odin.Services.Mediator;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Services.Util;

[assembly: InternalsVisibleTo("Odin.Hosting")]

namespace Odin.Services.Drives.Management;

#nullable enable

/// <summary>
/// Manages drive creation, metadata updates, and their overall definitions
/// </summary>
public class DriveManager : IDriveManager
{
    private static readonly string CacheKeyDrive = $"drive:v{StorageDriveData.CacheVersion}:";
    private static readonly string CacheKeyAllDrives = $"alldrives:v{StorageDriveData.CacheVersion}";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(2);
    private static readonly List<string> RootInvalidationTag = [TableDrivesCached.RootInvalidationTag];

    // IMPORTANT: We're not using the generic variant of ITenantLevel2Cache<> here.
    // This is so "invalidation tags" are in the same "namespace" as the ones in TableDrivesCached.
    private readonly ITenantLevel2Cache _driveCache;

    private readonly ILogger<DriveManager> _logger;
    private readonly IMediator _mediator;
    private readonly TenantContext _tenantContext;
    private readonly TableDrivesCached _tableDrives;
    private readonly ScopedIdentityConnectionFactory _scopedConnectionFactory;
    private readonly DrivePurgeRegistry _drivePurges;
    private readonly UninstalledApps _uninstalledApps;

    /// <summary>
    /// Manages drive creation, metadata updates, and their overall definitions
    /// </summary>
    public DriveManager(
        ILogger<DriveManager> logger,
        ITenantLevel2Cache driveCache,
        IMediator mediator,
        TenantContext tenantContext,
        TableDrivesCached tableDrives,
        ScopedIdentityConnectionFactory scopedConnectionFactory,
        DrivePurgeRegistry drivePurges,
        UninstalledApps uninstalledApps)
    {
        _uninstalledApps = uninstalledApps;
        _logger = logger;
        _driveCache = driveCache;
        _mediator = mediator;
        _tenantContext = tenantContext;
        _tableDrives = tableDrives;
        _scopedConnectionFactory = scopedConnectionFactory;
        _drivePurges = drivePurges;
    }

    // The mediator handlers for DriveDefinitionAddedNotification mutate caches (e.g.
    // OdinContextCache) that other connections will populate from the database. If we
    // publish mid-transaction, those caches can be rebuilt against an uncommitted
    // snapshot that doesn't yet contain the new drive, then stay stale until TTL.
    // Defer until commit so observers only see committed state.
    private Task PublishDriveDefinitionAddedAsync(DriveDefinitionAddedNotification notification) =>
        _scopedConnectionFactory.AfterCommitAsync(() => _mediator.Publish(notification));

    // The drive is stored: a failure to tell the sockets is logged, not thrown at the caller
    private Task PublishAppGrantsMayHaveChangedAsync(Guid? appId, IOdinContext odinContext) =>
        _scopedConnectionFactory.AfterCommitAsync(
            () => _mediator.Publish(new AppGrantsMayHaveChangedNotification { AppId = appId, OdinContext = odinContext }),
            logFailure: true);

    public async Task<StorageDrive> CreateDriveAsync(CreateDriveRequest request, IOdinContext odinContext)
    {
        // The owner console's, zero-knowledge drives included (an app creates through CreateDriveLockedByAppAsync)
        odinContext.Caller.AssertHasMasterKey();
        var (drive, _) = await CreateDriveInternalAsync(request, request.AppId ?? OwnerConsoleApp.AppId,
            appKeyStoreKey: null, odinContext);
        return drive;
    }

    /// <summary>
    /// Creates a drive for an app, as the app (#2248): its key is locked with the app's key store key, which the app's own
    /// request opens, and the returned copy goes on the app's grant.  On the app's own request the drive has no master-key
    /// copy until the owner is next present (<c>AppDriveService.EnsureOwnerKeyCopiesAsync</c>); the owner acting as the app
    /// makes it at once (<c>AppDriveService.CreateDriveAsOwnerAsync</c>).
    /// </summary>
    /// <remarks>
    /// Never zero knowledge: that drive's only copy is the owner's browser's, which an app can't make.
    /// </remarks>
    internal async Task<(StorageDrive Drive, SymmetricKeyEncryptedAes AppKeyCopy)> CreateDriveLockedByAppAsync(
        CreateDriveRequest request, Guid appId, SensitiveByteArray appKeyStoreKey, IOdinContext odinContext)
    {
        if (request.SharingModel.IsZeroKnowledgeDrive())
        {
            throw new OdinClientException("An app can't create a zero-knowledge drive yet; the owner console creates it",
                OdinClientErrorCode.ArgumentError);
        }

        // A system drive is made by the platform or the owner's browser (Vault, Email), and a well-known app's drive by
        // its install; an app that made one first would hold its key and every permission on it
        AssertAppMayCreate(request, appId, systemDrives: false);

        var (drive, appKeyCopy) = await CreateDriveInternalAsync(request, appId, appKeyStoreKey, odinContext);
        return (drive, appKeyCopy!);
    }

    /// <summary>
    /// Throws unless <paramref name="appId"/> may create the drive <paramref name="request"/> describes: one named for it,
    /// and not one the platform's tree gives another app.  A system drive only when <paramref name="systemDrives"/>: an
    /// install makes its own (Vault's), an app at work never does.
    /// </summary>
    internal static void AssertAppMayCreate(CreateDriveRequest request, Guid appId, bool systemDrives)
    {
        if (request.AppId.HasValue && request.AppId != appId)
        {
            throw new OdinSecurityException($"App {appId} can't create a drive for app {request.AppId}");
        }

        var alias = request.TargetDrive?.Alias?.Value;
        if (alias != null && ((!systemDrives && Reserved.IsSystemDrive(alias.Value)) || Reserved.IsDriveIdReservedForAnother(alias.Value, appId)))
        {
            throw new OdinSecurityException($"App {appId} can't create drive {alias}: it is a system drive or another app's");
        }
    }

    /// <summary>
    /// The request the owner's create-drive route makes a drive from: <paramref name="request"/> itself, but for a core
    /// app's drive (<see cref="Reserved.IsCoreAppDrive"/>) the server's definition with only the request's keys.  Throws
    /// when the request asks for a core app's drive with another sharing model than the server defines for it.
    /// </summary>
    /// <remarks>
    /// Not asked by <see cref="CreateDriveAsync"/>: the server's own definitions come through it, and so does the test
    /// helper that stands for an older identity, whose Chat drive is Server Share.
    /// </remarks>
    internal static CreateDriveRequest AsDefinedIfCoreAppDrive(CreateDriveRequest request)
    {
        if (request.TargetDrive?.Alias?.Value is not { } id || !Reserved.IsCoreAppDrive(id))
        {
            return request;
        }

        if (request.SharingModel != Reserved.SystemDriveSharingModel(id))
        {
            throw new OdinClientException(
                $"Drive {id} is a core app's, which the server defines {Reserved.SystemDriveSharingModel(id)}: it isn't made {request.SharingModel}",
                OdinClientErrorCode.InvalidDrive);
        }

        return Reserved.CoreAppDriveAsDefined(id, request.ZkKeys);
    }

    /// <summary>
    /// Throws for a core app's drive (<see cref="Reserved.IsCoreAppDrive"/>) that isn't there: for an install and the
    /// setup call's drives list, neither of which creates one.
    /// </summary>
    internal static void AssertNotAMissingCoreAppDrive(CreateDriveRequest request)
    {
        if (request.TargetDrive?.Alias?.Value is { } id && Reserved.IsCoreAppDrive(id))
        {
            throw new OdinClientException(
                $"Drive {id} is a core app's and isn't there yet: this request doesn't create it, " +
                "the server or the owner's browser at a password login does",
                OdinClientErrorCode.InvalidDrive);
        }
    }

    /// <param name="appKeyStoreKey">Null for the owner console, whose copy is locked with the master key; otherwise the
    /// app's key store key, and the copy it locks is stored on the drive and returned for the app's grant</param>
    private async Task<(StorageDrive Drive, SymmetricKeyEncryptedAes? AppKeyCopy)> CreateDriveInternalAsync(
        CreateDriveRequest request, Guid appId, SensitiveByteArray? appKeyStoreKey, IOdinContext odinContext)
    {
        if (string.IsNullOrEmpty(request.Name))
        {
            throw new OdinClientException("Name cannot be empty");
        }

        OdinValidationUtils.AssertIsValidTargetDriveValue(request.TargetDrive);

        if (request.OwnerOnly && request.AllowAnonymousReads)
        {
            throw new OdinClientException("A drive cannot be owner-only and allow anonymous reads",
                OdinClientErrorCode.CannotAllowAnonymousReadsOnOwnerOnlyDrive);
        }

        if (request.OwnerOnly && request.AllowSubscriptions)
        {
            throw new OdinClientException("A drive cannot be owner-only and allow subscriptions",
                OdinClientErrorCode.CannotAllowSubscriptionsOnOwnerOnlyDrive);
        }

        AssertListingFits(request.BlockEnumeration, request.AllowSubscriptions);

        var zeroKnowledge = request.AssertSharingModel();

        var existingDriveByTargetDriveAsync = await _tableDrives.GetByTargetDriveAsync(request.TargetDrive.Alias, request.TargetDrive.Type);
        if (null != existingDriveByTargetDriveAsync)
        {
            throw new OdinClientException("Drive by alias and type already exists", OdinClientErrorCode.InvalidDrive);
        }

        // The purge deletes by drive id, so a drive re-created under the alias before it finishes would lose files.
        // A drive's id is its alias, which is why the alias is the key here.
        if (await _drivePurges.GetAsync(request.TargetDrive.Alias) is { Kind: DrivePurgeKind.Delete } purge)
        {
            var deleted = string.IsNullOrWhiteSpace(purge.Name) ? "A deleted drive" : $"The deleted drive '{purge.Name}'";
            var lastError = purge.LastError == null ? "" : $" Its last attempt failed: {purge.LastError}";
            throw new OdinClientException(
                $"{deleted} still uses this alias: its files and folders are being removed in the background. " +
                $"Create this drive again once that deletion has finished, or retry the deletion if it has stopped.{lastError}",
                OdinClientErrorCode.DriveStillBeingDeleted);
        }

        // A system drive of an app the owner uninstalled (#2138) would belong to nothing that could delete it.  Installing
        // the app again takes it off the list first.
        var uninstalled = await _uninstalledApps.GetAsync();
        if (Provisioner.IsOwnedByAny(request.TargetDrive, uninstalled) ||
            (request.AppId is { } owningApp && uninstalled.Contains(owningApp)))
        {
            throw new OdinClientException("The app that owns this drive was uninstalled; install it again first",
                OdinClientErrorCode.OwningAppUninstalled);
        }

        // Both slugs are the caller's to name (#1901): missing, empty, whitespace-only or malformed is a
        // client error. A slug is a URL segment and a wire address other identities resolve against, so
        // the server never makes one up and never changes one beyond lowercasing it (OdinSlug).
        var driveSlug = OdinSlug.Required(request.DriveSlug, nameof(request.DriveSlug));
        var driveTypeSlug = OdinSlug.Required(request.DriveTypeSlug, nameof(request.DriveTypeSlug));

        // Every drive has an owner, appId. A request that names no app is the owner acting as themselves -- the
        // wallet drive, an ad-hoc drive from the console -- and those belong to the owner-console app.
        // Nothing is stored ownerless; see OwnerConsoleApp.AppId for why that matters.

        // The app is taken on trust here: stored, never resolved, and NOT required to be registered.
        // Registration cannot come first.  ExchangeGrantService resolves every drive a registration
        // grants and throws if one is missing, so an app's drives have to exist before the app does --
        // Provisioner.EnsureAllAsync relies on that ordering, and so does the owner console for
        // third-party apps (create the drives, then RegisterApp).  Requiring a registration here would
        // close the loop on itself and make registering any app that asks for a new drive impossible.
        //
        // The check lives on set-owner and reassign-owner instead (OwnerDriveManagementController, which
        // requires a registration): there the drive already exists and the caller is a person at a
        // console naming an app by hand, so a mistyped id is a real risk and the ordering cannot bite.
        // A drive created against an id nobody ever registers is addressed at nothing until one does,
        // and reassign-owner can move it.
        // Without this a duplicate would reach the insert and surface as a raw
        // UNIQUE(identityId, AppId, DriveSlug) violation instead of a client error.
        var taken = await SlugsHeldByAppAsync(appId);

        if (taken.Contains(driveSlug))
        {
            // Refuse rather than suffix. A supplied slug is an address the caller intends to
            // resolve against; handing back "news-2" would look like success and silently give
            // them a different one. Re-creating the same drive is not this case -- an existing
            // alias+type is already rejected above -- so this is always a different drive
            // claiming a name the app holds.
            throw new OdinClientException(
                $"Drive slug '{driveSlug}' is already used by another drive on this app",
                OdinClientErrorCode.IdAlreadyExists);
        }

        var id = request.TargetDrive.Alias.Value;
        var keys = zeroKnowledge
            ? BrowserMadeKeys(request.ZkKeys)
            : ServerMadeKeys(id, appKeyStoreKey ?? odinContext.Caller.GetMasterKey());
        // The owner acting as the app (AppDriveService.CreateDriveAsOwnerAsync) holds the master key, so the owner's copy is
        // made now; an app's own request waits for the owner's next session (AppDriveService.EnsureOwnerKeyCopiesAsync)
        var masterKeyCopy = appKeyStoreKey == null ? keys.LockedCopy
            : odinContext.Caller.HasMasterKey ? new SymmetricKeyEncryptedAes(odinContext.Caller.GetMasterKey(), keys.StorageKey)
            : null;

        var driveData = new StorageDriveDetails()
        {
            TargetDriveInfo = request.TargetDrive,
            Metadata = request.Metadata,
            AllowAnonymousReads = request.AllowAnonymousReads,
            AllowSubscriptions = request.AllowSubscriptions,
            AllowCdn = request.AllowCdn,
            RequirePayloadHashes = request.RequirePayloadHashes,
            BlockEnumeration = request.BlockEnumeration,
            OwnerOnly = request.OwnerOnly,
            Attributes = request.Attributes,
            AppKeyEncryptedStorageKey = appKeyStoreKey == null ? null : keys.LockedCopy
        };

        var record = new DrivesRecord
        {
            DriveId = id,
            DriveName = request.Name,
            DriveType = request.TargetDrive.Type.Value,
            MasterKeyEncryptedStorageKeyJson = masterKeyCopy == null ? null : OdinSystemSerializer.Serialize(masterKeyCopy),
            EncryptedIdIv64 = keys.EncryptedIdIv.ToBase64(),
            EncryptedIdValue64 = keys.EncryptedIdValue.ToBase64(),
            detailsJson = OdinSystemSerializer.Serialize(driveData),
            StorageKeyCheckValue = id,

            // Columns, not details -- see ToRecord. Every drive carries all three: the slugs are the
            // caller's or derived above, and AppId is the caller's app or the owner console.
            AppId = appId,
            DriveSlug = driveSlug,
            DriveTypeSlug = driveTypeSlug,
            WriteOnlyKeyPair = DriveWriteOnlyKey.Serialize(keys.WriteOnlyKeyPair),

            SharingModel = (int)request.SharingModel,
            ZkMasterKeyEncryptedStorageKey = request.ZkKeys?.ZkMasterKeyEncryptedStorageKey,
            ZkStorageKeyEncryptedWriteOnlyPrivateKey = request.ZkKeys?.ZkStorageKeyEncryptedWriteOnlyPrivateKey
        };

        AssertKeyCopies(id, request.SharingModel, record.MasterKeyEncryptedStorageKeyJson != null,
            record.ZkMasterKeyEncryptedStorageKey != null, driveData.AppKeyEncryptedStorageKey != null);

        try
        {
            if (!await _tableDrives.TryInsertAsync(record))
            {
                throw new OdinClientException("Existing drive", OdinClientErrorCode.InvalidDrive);
            }
        }
        finally
        {
            keys.StorageKey?.Wipe();
        }

        var storageDrive = ToStorageDrive(ToStorageDriveData(record));
        storageDrive.CreateDirectories();

        _logger.LogDebug("Created a new Drive - {drive}", storageDrive.TargetDriveInfo);

        await PublishDriveDefinitionAddedAsync(new DriveDefinitionAddedNotification
        {
            IsNewDrive = true,
            Drive = storageDrive,
            OdinContext = odinContext,
        });

        return (storageDrive, appKeyStoreKey == null ? null : keys.LockedCopy);
    }

    public async Task SetDriveReadModeAsync(Guid driveId, bool allowAnonymous, IOdinContext odinContext)
    {
        var storageDrive = await DriveToChangeAsync(driveId, refuseSystemDrive: true, odinContext);

        if (storageDrive.OwnerOnly && allowAnonymous)
        {
            throw new OdinSecurityException("Cannot set Owner Only drive to allow anonymous");
        }

        //only change if needed
        if (storageDrive.AllowAnonymousReads != allowAnonymous)
        {
            // Asked before the drive changes: it may be the cached instance
            DriveSettings.AssertChangeFits(storageDrive.SharingModel, allowAnonymousReads: allowAnonymous);
            storageDrive.AllowAnonymousReads = allowAnonymous;
            await SaveDriveChangeAsync(storageDrive, odinContext);
            await EveryAppsGrantsMayHaveChangedAsync(odinContext);
        }
    }

    public async Task SetDriveAllowSubscriptionsAsync(Guid driveId, bool allowSubscriptions, IOdinContext odinContext)
    {
        var storageDrive = await DriveToChangeAsync(driveId, refuseSystemDrive: true, odinContext);

        if (storageDrive.OwnerOnly && allowSubscriptions)
        {
            throw new OdinSecurityException("Cannot set Owner Only drive to allow anonymous");
        }

        AssertListingFits(storageDrive.BlockEnumeration, allowSubscriptions);

        //only change if needed
        if (storageDrive.AllowSubscriptions != allowSubscriptions)
        {
            DriveSettings.AssertChangeFits(storageDrive.SharingModel, allowSubscriptions: allowSubscriptions);
            storageDrive.AllowSubscriptions = allowSubscriptions;
            await SaveDriveChangeAsync(storageDrive, odinContext);
        }
    }

    public async Task SetDriveRequirePayloadHashesAsync(Guid driveId, bool requirePayloadHashes, IOdinContext odinContext)
    {
        var storageDrive = await DriveToChangeAsync(driveId, refuseSystemDrive: false, odinContext);

        //only change if needed
        if (storageDrive.RequirePayloadHashes != requirePayloadHashes)
        {
            storageDrive.RequirePayloadHashes = requirePayloadHashes;
            await SaveDriveChangeAsync(storageDrive, odinContext);
        }
    }

    /// <summary>
    /// Lets only the owner, the owner's apps and the server list the drive, or lets everyone who reads it list it again.
    /// On any drive, a system drive too.
    /// </summary>
    public async Task SetDriveBlockEnumerationAsync(Guid driveId, bool blockEnumeration, IOdinContext odinContext)
    {
        var storageDrive = await DriveToChangeAsync(driveId, refuseSystemDrive: false, odinContext);
        AssertListingFits(blockEnumeration, storageDrive.AllowSubscriptions);

        if (storageDrive.BlockEnumeration != blockEnumeration)
        {
            storageDrive.BlockEnumeration = blockEnumeration;
            await SaveDriveChangeAsync(storageDrive, odinContext);
        }
    }

    /// <summary>
    /// The upgrades' reset of a drive the owner made before it became a system drive (Filesync, Photos: #2136), whose
    /// settings an owner can no longer change, but block listing: unarchives it and stores the settings its built-in definition gives.
    /// </summary>
    public async Task ResetToDefinitionAsync(Guid driveId, CreateDriveRequest definition, IOdinContext odinContext)
    {
        if (definition.TargetDrive.Alias.Value != driveId || !Reserved.IsSystemDrive(driveId))
        {
            throw new OdinSystemException($"Drive {driveId} is reset only to its own built-in definition");
        }

        var storageDrive = await DriveToChangeAsync(driveId, refuseSystemDrive: false, odinContext);

        // Anyone reads it before or after: its anonymous reads, or its archiving, changes every app's grants
        var everyApp = storageDrive.AllowAnonymousReads != definition.AllowAnonymousReads ||
                       (storageDrive.IsArchived && (storageDrive.AllowAnonymousReads || definition.AllowAnonymousReads));
        storageDrive.IsArchived = false;
        storageDrive.AllowAnonymousReads = definition.AllowAnonymousReads;
        storageDrive.AllowSubscriptions = definition.AllowSubscriptions;
        storageDrive.BlockEnumeration = definition.BlockEnumeration;
        await SaveDriveChangeAsync(storageDrive, odinContext);

        if (everyApp)
        {
            await EveryAppsGrantsMayHaveChangedAsync(odinContext);
        }
    }

    /// <summary>
    /// Every app's grants list the drives anyone may read, and whether a drive they hold is zero knowledge; the drive's
    /// own notification, which can't say what changed, re-checks only its owning app
    /// </summary>
    private Task EveryAppsGrantsMayHaveChangedAsync(IOdinContext odinContext) =>
        PublishAppGrantsMayHaveChangedAsync(null, odinContext);

    public async Task SetDriveAllowCdnAsync(Guid driveId, bool allowCdn, IOdinContext odinContext)
    {
        // Deliberately no system-drive or owner-only guard here, unlike the sibling setters. The
        // rule this flag replaced put every drive - system drives and owner-only drives included -
        // in the CDN list, so refusing either here would take away something that already works.
        // Tightening that is a separate decision, not a side effect of introducing the flag.
        var storageDrive = await DriveToChangeAsync(driveId, refuseSystemDrive: false, odinContext);

        //only change if needed
        if (storageDrive.IsCdnEnabled() != allowCdn)
        {
            DriveSettings.AssertChangeFits(storageDrive.SharingModel, allowCdn: allowCdn);
            storageDrive.SetCdnEnabled(allowCdn);
            await SaveDriveChangeAsync(storageDrive, odinContext);
        }
    }

    /// <summary>
    /// A drive nobody but the owner may list can't let followers subscribe: the feed would push every file to them.
    /// </summary>
    private static void AssertListingFits(bool blockEnumeration, bool allowSubscriptions)
    {
        if (blockEnumeration && allowSubscriptions)
        {
            throw new OdinClientException("A drive that blocks enumeration cannot allow subscriptions",
                OdinClientErrorCode.CannotAllowSubscriptionsOnDriveThatBlocksEnumeration);
        }
    }

    /// <summary>
    /// The drive a setter changes, for the owner console or the app that owns it (<see cref="AssertCallerMayManage"/>):
    /// refused when it doesn't exist, and when <paramref name="refuseSystemDrive"/> and it is a system drive.
    /// </summary>
    private async Task<StorageDrive> DriveToChangeAsync(Guid driveId, bool refuseSystemDrive, IOdinContext odinContext)
    {
        var storageDrive = await GetDriveAsync(driveId) ??
                           throw new OdinClientException($"Invalid drive id {driveId}", OdinClientErrorCode.InvalidDrive);
        AssertCallerMayManage(storageDrive.Id, storageDrive.AppId, odinContext);

        if (refuseSystemDrive && Reserved.IsSystemDrive(storageDrive.Id))
        {
            throw new OdinSecurityException("Cannot change system drive");
        }

        return storageDrive;
    }

    /// <summary>
    /// Who may change a drive's settings, metadata and attributes, archive it, empty it or delete it (#2248): the owner
    /// console (master key) any drive; otherwise the owner acting through an app, and only on a non-system drive that app
    /// owns.  As <c>CircleMembershipService.AssertCircleIsTheApps</c> rules for circles.
    /// </summary>
    /// <remarks>
    /// No permission key: owning the drive is the whole of an app's authority over it (<see cref="CallingApp"/>), and none
    /// of these changes uses the master key for cryptography.  A system drive's settings are the owner's to change (and
    /// only block listing among them), so an app may change none, its own included.  Moving a drive to another app stays the owner console's; zero-knowledge
    /// conversion the app asks for and the owner's browser does (ZkDriveConversionService).
    /// </remarks>
    internal static void AssertCallerMayManage(Guid driveId, Guid driveAppId, IOdinContext odinContext)
    {
        if (odinContext.Caller.HasMasterKey)
        {
            return;
        }

        var callerAppId = CallingApp.Id(odinContext, $"Caller cannot change drive {driveId}; it is not an app");
        if (!CallingApp.Owns(driveAppId, callerAppId) || Reserved.IsSystemDrive(driveId))
        {
            throw new OdinSecurityException(
                $"App {callerAppId} cannot change drive {driveId}; an app changes only a non-system drive it owns");
        }
    }

    /// <summary>As <see cref="DriveToChangeAsync"/>, read past the cache, for the setters that store without telling anyone.</summary>
    private async Task<StorageDriveData> DriveDataToChangeAsync(Guid driveId, IOdinContext odinContext)
    {
        var storageDrive = await GetDriveInternal(driveId) ??
                           throw new OdinClientException($"Invalid drive id {driveId}", OdinClientErrorCode.InvalidDrive);
        AssertCallerMayManage(storageDrive.Id, storageDrive.AppId, odinContext);
        return storageDrive;
    }

    /// <summary>Stores a setter's change and tells whoever follows the drive's definition.</summary>
    private async Task SaveDriveChangeAsync(StorageDrive storageDrive, IOdinContext odinContext)
    {
        await _tableDrives.UpsertAsync(ToRecord(storageDrive.Data));

        await PublishDriveDefinitionAddedAsync(new DriveDefinitionAddedNotification
        {
            IsNewDrive = false,
            Drive = storageDrive,
            OdinContext = odinContext
        });
    }

    public async Task SetArchiveDriveFlagAsync(Guid driveId, bool value, IOdinContext odinContext)
    {
        var storageDrive = await GetDriveAsync(driveId);

        if (storageDrive == null)
        {
            throw new OdinClientException($"Invalid drive id {driveId}", OdinClientErrorCode.InvalidDrive);
        }

        AssertCallerMayManage(storageDrive.Id, storageDrive.AppId, odinContext);

        if (Reserved.IsSystemDrive(storageDrive.Id))
        {
            throw new OdinClientException("Cannot archive system drive");
        }

        //only change if needed
        if (storageDrive.IsArchived != value)
        {
            _logger.LogDebug("Archiving Drive - new value: {e}", value);
            storageDrive.IsArchived = value;

            var affected = await _tableDrives.UpsertAsync(ToRecord(storageDrive.Data));
            _logger.LogDebug("Archiving Drive - rows affected value: {e}", affected);

            var freshAndNewRecord = await _tableDrives.GetDriveDirectAsync(driveId);
            var cachedRecord = await _tableDrives.GetAsync(driveId);

            _logger.LogDebug("freshAndCleanClean: [{fresh}]", freshAndNewRecord?.detailsJson ?? "empty");
            _logger.LogDebug("cachedVersion: [{cache}]", cachedRecord?.detailsJson ?? "empty");

            if (affected != 1)
            {
                throw new OdinSystemException($"Archive drive should have updated 1 and only 1 row.  Number updated: {affected}");
            }

            await PublishDriveDefinitionAddedAsync(new DriveDefinitionAddedNotification
            {
                IsNewDrive = false,
                Drive = storageDrive,
                OdinContext = odinContext,
            });

            // Only a drive that isn't archived is among the drives anyone may read, which every app's grants list
            if (storageDrive.AllowAnonymousReads)
            {
                await EveryAppsGrantsMayHaveChangedAsync(odinContext);
            }
        }
    }

    /// <summary>
    /// Sets a drive's owning app and address.  Migration only.
    /// </summary>
    /// <remarks>
    /// There is no other way in: <see cref="CreateDriveAsync"/> sets these once and nothing updates them,
    /// because a slug is a wire address other identities resolve against.  This exists because the tree
    /// is the source of truth for the drives it declares, and it corrects rather than fills -- a drive
    /// carrying a value an earlier build wrote is moved to what the tree now says.
    /// <para>
    /// Note it does <b>not</b> refuse protected drives, unlike every other setter here.  All fourteen are
    /// protected, so guarding on that would make it useless for the one job it has.
    /// </para>
    /// </remarks>
    internal async Task<bool> ApplyAddressAsync(Guid driveId, Guid appId, OdinSlug driveSlug,
        OdinSlug driveTypeSlug, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();

        var storageDrive = await GetDriveInternal(driveId);
        if (storageDrive == null)
        {
            throw new OdinClientException($"Invalid drive id {driveId}", OdinClientErrorCode.InvalidDrive);
        }

        if (storageDrive.AppId == appId && storageDrive.DriveSlug == driveSlug &&
            storageDrive.DriveTypeSlug == driveTypeSlug)
        {
            return false;
        }

        storageDrive.AppId = appId;
        storageDrive.DriveSlug = driveSlug;
        storageDrive.DriveTypeSlug = driveTypeSlug;

        await _tableDrives.UpsertAsync(ToRecord(storageDrive));
        return true;
    }

    /// <summary>
    /// Mints the drive's write-only keypair if it has none, for the v14 -&gt; v15 backfill.  Returns
    /// false when one is already there.
    /// </summary>
    /// <remarks>
    /// Migration-only, for the same reason <see cref="ApplyAddressAsync"/> is: minting needs the drive's
    /// storage key, which no ordinary write path has cause to reach.  It is taken from the caller's own
    /// grant rather than by decrypting <c>MasterKeyEncryptedStorageKey</c> with the master key: the two
    /// yield the same key, but sourcing it from the grant is what the escrow actually means -- the
    /// private half is sealed under the key that grants access to this drive.
    /// <para>
    /// Never overwrites.  Replacing a live keypair would strand every deposit already sealed to the old
    /// public half, so a drive that has one is skipped and the run stays repeatable.  Key rotation is a
    /// separate feature with its own grace-window handling (docs/archive/drive-addressing.md).
    /// </para>
    /// </remarks>
    internal async Task<bool> EnsureWriteOnlyKeyPairAsync(Guid driveId, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();

        var storageDrive = await GetDriveInternal(driveId);
        if (storageDrive == null)
        {
            throw new OdinClientException($"Invalid drive id {driveId}", OdinClientErrorCode.InvalidDrive);
        }

        if (storageDrive.WriteOnlyKeyPair != null)
        {
            return false;
        }

        // Throws OdinSecurityException when the caller holds no grant on this drive.  Not wiped: the
        // key belongs to the caller's permission group, which goes on using it after this returns.
        var storageKey = odinContext.PermissionsContext.GetDriveStorageKey(driveId);

        storageDrive.WriteOnlyKeyPair = DriveWriteOnlyKey.CreateKeyPair(storageKey);

        await _tableDrives.UpsertAsync(ToRecord(storageDrive));
        return true;
    }

    /// <summary>
    /// Writes the master-key copy of a drive's key, for a Server Share drive an app created without one (#2248);
    /// false when the drive has one, or is zero knowledge.  <paramref name="storageKey"/> is checked against the drive
    /// before it is locked.  The app's copy stays: a change written from a read before this one puts the drive back to
    /// waiting, and the next catch-up makes the copy again, rather than leaving it with no copy the server opens.
    /// </summary>
    internal async Task<bool> SetMasterKeyCopyAsync(Guid driveId, SensitiveByteArray storageKey, IOdinContext odinContext)
    {
        var masterKey = odinContext.Caller.GetMasterKey();

        var storageDrive = await GetDriveInternal(driveId) ??
                           throw new OdinClientException($"Invalid drive id {driveId}", OdinClientErrorCode.InvalidDrive);
        if (storageDrive.MasterKeyEncryptedStorageKey != null || storageDrive.SharingModel.IsZeroKnowledgeDrive())
        {
            return false;
        }

        ToStorageDrive(storageDrive).AssertValidStorageKey(storageKey);
        storageDrive.MasterKeyEncryptedStorageKey = new SymmetricKeyEncryptedAes(masterKey, storageKey);
        await _tableDrives.UpsertAsync(ToRecord(storageDrive));
        return true;
    }

    /// <summary>
    /// Gives a drive new keys made in the browser and drops the master-key copy, making it zero
    /// knowledge.  Callers check first that no file uses the old key (ZeroKnowledgeKeyService).
    /// </summary>
    /// <remarks>
    /// Replaces rather than re-locks: the server made the old drive key and write-only key pair, so it
    /// has seen both.  The old key's copies in app and circle grants are left alone; nothing is locked
    /// with it any more, and <see cref="StorageDrive.AssertValidStorageKey"/> refuses it from now on
    /// because the drive id is encrypted with the new key.
    /// </remarks>
    internal async Task ApplyZeroKnowledgeKeysAsync(Guid driveId, string zkMasterKeyEncryptedStorageKey,
        byte[] encryptedIdIv, byte[] encryptedIdValue, EccFullKeyData writeOnlyPublicKey,
        string zkStorageKeyEncryptedWriteOnlyPrivateKey, IOdinContext odinContext)
    {
        await ApplyZeroKnowledgeKeysAsync(driveId, DriveSharingModel.Private, zkMasterKeyEncryptedStorageKey,
            (encryptedIdIv, encryptedIdValue), writeOnlyPublicKey, zkStorageKeyEncryptedWriteOnlyPrivateKey, odinContext);
    }

    /// <summary>
    /// Makes a drive zero knowledge while it keeps its key: the browser re-locked the key with the zero-knowledge
    /// master key, and the master-key copy goes (docs/zero-knowledge-drive-api-plan.md, 3.3).  The encrypted drive id
    /// stays, made with the same key: on a drive older than the alias migration it encrypts the old id
    /// (<see cref="StorageDriveData.TempOriginalDriveId"/>), not <see cref="StorageDrive.Id"/>.  The write-only key pair
    /// is the browser's new one: the server made the old one, so it has seen its private half.
    /// </summary>
    internal Task ApplyZeroKnowledgeKeysKeepingKeyAsync(Guid driveId, DriveSharingModel sharingModel,
        string zkMasterKeyEncryptedStorageKey, EccFullKeyData writeOnlyPublicKey,
        string zkStorageKeyEncryptedWriteOnlyPrivateKey, IOdinContext odinContext) =>
        ApplyZeroKnowledgeKeysAsync(driveId, sharingModel, zkMasterKeyEncryptedStorageKey, newEncryptedId: null,
            writeOnlyPublicKey, zkStorageKeyEncryptedWriteOnlyPrivateKey, odinContext);

    private async Task ApplyZeroKnowledgeKeysAsync(Guid driveId, DriveSharingModel sharingModel,
        string zkMasterKeyEncryptedStorageKey, (byte[] iv, byte[] value)? newEncryptedId, EccFullKeyData writeOnlyPublicKey,
        string zkStorageKeyEncryptedWriteOnlyPrivateKey, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();
        if (!sharingModel.IsZeroKnowledgeDrive())
        {
            throw new OdinSystemException($"A drive without a master-key copy can't be {sharingModel}");
        }

        var storageDrive = await GetDriveInternal(driveId);
        if (storageDrive == null)
        {
            throw new OdinClientException($"Invalid drive id {driveId}", OdinClientErrorCode.InvalidDrive);
        }

        var (anonymous, cdn, subscriptions) = (storageDrive.AllowAnonymousReads, storageDrive.AllowCdn, storageDrive.AllowSubscriptions);
        var settingsTurnedOff = DriveSettings.FitForConversion(storageDrive, sharingModel);
        storageDrive.MasterKeyEncryptedStorageKey = null;
        // And the copy locked with the creating app's key store key (#2248), which the server could open as well
        storageDrive.AppKeyEncryptedStorageKey = null;
        storageDrive.SharingModel = sharingModel; // how an existing drive becomes zero knowledge (a new one is created as one)
        storageDrive.ZkMasterKeyEncryptedStorageKey = zkMasterKeyEncryptedStorageKey;
        if (newEncryptedId is var (iv, value))
        {
            storageDrive.EncryptedIdIv = iv;
            storageDrive.EncryptedIdValue = value;
            storageDrive.TempOriginalDriveId = storageDrive.Id; // what the browser encrypted
        }

        storageDrive.WriteOnlyKeyPair = writeOnlyPublicKey;
        storageDrive.ZkStorageKeyEncryptedWriteOnlyPrivateKey = zkStorageKeyEncryptedWriteOnlyPrivateKey;

        var affected = await _tableDrives.UpsertAsync(ToRecord(storageDrive));
        if (affected != 1)
        {
            throw new OdinSystemException(
                $"Converting a drive should have updated 1 and only 1 row.  Number updated: {affected}");
        }

        _logger.LogInformation("Drive {driveId} is now zero knowledge", driveId);
        await EveryAppsGrantsMayHaveChangedAsync(odinContext);
        if (settingsTurnedOff)
        {
            _logger.LogInformation("Converting drive {driveId} turned off anonymous reads: {anonymous}, CDN: {cdn}, subscriptions: {subscriptions}",
                driveId, anonymous, cdn, subscriptions);

            // As the setters do when they change one
            await PublishDriveDefinitionAddedAsync(new DriveDefinitionAddedNotification
            {
                IsNewDrive = false,
                Drive = ToStorageDrive(storageDrive),
                OdinContext = odinContext
            });
        }
    }

    public async Task UpdateMetadataAsync(Guid driveId, string metadata, IOdinContext odinContext)
    {
        var storageDrive = await DriveDataToChangeAsync(driveId, odinContext);

        storageDrive.Metadata = metadata;
        await _tableDrives.UpsertAsync(ToRecord(storageDrive));
    }

    /// <summary>
    /// The slugs <paramref name="appId"/> already holds -- what a derived slug must avoid and what a
    /// supplied one is refused against.
    /// </summary>
    /// <remarks>
    /// Scoped to the app because the constraint is: <c>UNIQUE(identityId, AppId, DriveSlug)</c> lets
    /// feed/news and chat/news coexist.  Deduping across the whole identity would hand the second one
    /// "news-2" -- a permanent address nobody asked for, for a collision the schema permits.
    /// <paramref name="exceptDriveId"/> leaves out the drive being moved, whose own slug is not a
    /// collision with itself.
    /// </remarks>
    private async Task<HashSet<OdinSlug>> SlugsHeldByAppAsync(Guid appId, Guid? exceptDriveId = null)
    {
        var (existingDrives, _, _) = await _tableDrives.GetList(int.MaxValue, null);
        return existingDrives
            .Where(d => d.AppId == appId && d.DriveId != exceptDriveId)
            .Select(d => new OdinSlug(d.DriveSlug))
            .ToHashSet();
    }

    /// <summary>
    /// Hands one of the owner's own drives to an app, once, and gives it the address that goes with
    /// being owned by one.
    /// </summary>
    /// <remarks>
    /// A drive the owner made for themselves belongs to the owner console, and a drive predating that
    /// rule carries no owner at all; either way nothing but the console can address it.  This is how the
    /// owner corrects that for a drive that should have been an app's all along.
    /// <para>
    /// One way.  A drive that already names an app is refused rather than moved, for the reason
    /// <c>CircleDefinitionService.SetOwningAppAsync</c> refuses the same: the slug is an address other
    /// identities resolve against, and moving a drive between apps changes that address underneath
    /// them.  Filling an empty one cannot invalidate an address that never existed.
    /// </para>
    /// <para>
    /// Provisioned drives are refused outright.  They already belong to the app that ships them, and
    /// which app that is comes from the tree -- not from the owner guessing (<see cref="Reserved.IsSystemDrive"/>; a
    /// drive's id is its alias).
    /// </para>
    /// <para>
    /// Slug and type slug are required, as on <see cref="CreateDriveAsync"/> (#1901): the caller names
    /// the new address, and a collision inside the same app is refused rather than suffixed.
    /// </para>
    /// </remarks>
    public async Task SetDriveOwningAppAsync(Guid driveId, Guid appId, OdinSlug driveSlug, OdinSlug driveTypeSlug,
        IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();

        var storageDrive = await GetDriveAsync(driveId);
        if (storageDrive == null)
        {
            throw new OdinClientException($"Invalid drive id {driveId}", OdinClientErrorCode.InvalidDrive);
        }

        if (Reserved.IsSystemDrive(storageDrive.Id))
        {
            throw new OdinClientException("Cannot set the owning app of a system drive",
                OdinClientErrorCode.CannotSetOwningAppOnSystemDrive);
        }

        if (storageDrive.AppId != OwnerConsoleApp.AppId)
        {
            throw new OdinClientException(
                $"Drive {driveId} already belongs to app {storageDrive.AppId}; ownership cannot be reassigned",
                OdinClientErrorCode.DriveAlreadyHasOwningApp);
        }

        // Both slugs are the caller's to name (#1901): nothing is kept or derived.  Adoption changes the
        // app half of the address regardless, so the caller states the whole new address.
        OdinSlug.Required(driveSlug, nameof(driveSlug));
        OdinSlug.Required(driveTypeSlug, nameof(driveTypeSlug));

        var taken = await SlugsHeldByAppAsync(appId);
        if (taken.Contains(driveSlug))
        {
            // Without this a duplicate would reach the insert as a raw UNIQUE violation.
            throw new OdinClientException(
                $"Drive slug '{driveSlug}' is already used by another drive on this app",
                OdinClientErrorCode.IdAlreadyExists);
        }

        storageDrive.AppId = appId;
        storageDrive.DriveSlug = driveSlug;
        storageDrive.DriveTypeSlug = driveTypeSlug;

        var affected = await _tableDrives.UpsertAsync(ToRecord(storageDrive.Data));
        if (affected != 1)
        {
            throw new OdinSystemException(
                $"Setting a drive's owning app should have updated 1 and only 1 row.  Number updated: {affected}");
        }

        _logger.LogInformation("Drive {driveId} adopted by app {appId} as slug '{slug}'",
            driveId, appId, driveSlug);

        // Same notification the archive path publishes: the definition changed, and the caches keyed
        // on it have to be told regardless of which field moved.
        await PublishDriveDefinitionAddedAsync(new DriveDefinitionAddedNotification
        {
            IsNewDrive = false,
            Drive = storageDrive,
            OdinContext = odinContext,
        });
    }

    /// <summary>
    /// Moves a drive from the app that owns it to another, with a new address.  The escape hatch out
    /// of <see cref="SetDriveOwningAppAsync"/>'s one-way rule.
    /// </summary>
    /// <remarks>
    /// Master key required, not merely owner: an app is the owner acting, and an app that could move
    /// a drive to itself could help itself to the drive's address.
    /// <para>
    /// The address breaks, and that is not a side effect to be smoothed over -- it is what this does.
    /// A drive answers at <c>/apps/{appSlug}/drives/{driveSlug}</c>, so moving it changes the first
    /// half and the old address stops resolving for every remote identity holding it. There is no
    /// forwarding and no alias.
    /// </para>
    /// <para>
    /// The slug is therefore required rather than derived or kept: the caller has to say what the new
    /// address is instead of discovering it afterwards.
    /// </para>
    /// <para>
    /// Provisioned drives are refused, as they are for adoption: they belong to the app that ships
    /// them and provisioning re-stamps whatever it finds.
    /// </para>
    /// </remarks>
    public async Task ReassignDriveOwningAppAsync(Guid driveId, Guid appId, OdinSlug driveSlug,
        OdinSlug driveTypeSlug, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();

        var storageDrive = await GetDriveAsync(driveId);
        if (storageDrive == null)
        {
            throw new OdinClientException($"Invalid drive id {driveId}", OdinClientErrorCode.InvalidDrive);
        }

        if (Reserved.IsSystemDrive(storageDrive.Id))
        {
            throw new OdinClientException("Cannot reassign the owning app of a system drive",
                OdinClientErrorCode.CannotSetOwningAppOnSystemDrive);
        }

        // Its only copy of the key is locked with its app's key store key, which the catch-up finds by the owning app
        // (#2248).  The owner's session makes the master-key copy before this can be asked, so this is a race only.
        if (storageDrive.AwaitsOwnerKeyCopy)
        {
            throw new OdinClientException($"Drive {driveId} is waiting for its owner's copy of its key; try again");
        }

        // Required, not optional. Deriving one here would pick the new address on the caller's
        // behalf at the one moment the old one stops working.
        OdinSlug.Required(driveSlug, nameof(driveSlug));
        OdinSlug.Required(driveTypeSlug, nameof(driveTypeSlug));

        // Scoped to the *new* app: the drive is arriving somewhere it has not been, and the slug that
        // was free under the old owner says nothing about this one.
        var taken = await SlugsHeldByAppAsync(appId, exceptDriveId: driveId);

        if (taken.Contains(driveSlug))
        {
            throw new OdinClientException(
                $"Drive slug '{driveSlug}' is already used by another drive on this app",
                OdinClientErrorCode.IdAlreadyExists);
        }

        var previousAppId = storageDrive.AppId;
        var previousSlug = storageDrive.DriveSlug;

        storageDrive.AppId = appId;
        storageDrive.DriveSlug = driveSlug;
        storageDrive.DriveTypeSlug = driveTypeSlug;

        // Locked with the previous app's key store key, which the catch-up would never open again; the drive has its
        // master-key copy (refused above otherwise)
        storageDrive.Data.AppKeyEncryptedStorageKey = null;

        var affected = await _tableDrives.UpsertAsync(ToRecord(storageDrive.Data));
        if (affected != 1)
        {
            throw new OdinSystemException(
                $"Reassigning a drive should have updated 1 and only 1 row.  Number updated: {affected}");
        }

        // Warning, not information: an address other identities resolve against has just stopped
        // resolving, and the previous one is worth having in the log when someone asks why.
        _logger.LogWarning(
            "Drive {driveId} moved from app {previousAppId} slug '{previousSlug}' to app {appId} slug '{slug}'; " +
            "the previous address no longer resolves",
            driveId, previousAppId, previousSlug, appId, driveSlug);

        await PublishDriveDefinitionAddedAsync(new DriveDefinitionAddedNotification
        {
            IsNewDrive = false,
            Drive = storageDrive,
            OdinContext = odinContext,
        });

        // The drive's notification names only its new app
        if (!OwnerConsoleApp.IsOwnerConsole(previousAppId))
        {
            await PublishAppGrantsMayHaveChangedAsync(previousAppId, odinContext);
        }
    }

    public async Task UpdateAttributesAsync(Guid driveId, Dictionary<string, string> attributes, IOdinContext odinContext)
    {
        var storageDrive = await DriveDataToChangeAsync(driveId, odinContext);

        DriveSettings.AssertChangeFits(storageDrive.SharingModel, attributes: attributes);
        storageDrive.Attributes = attributes;

        await _tableDrives.UpsertAsync(ToRecord(storageDrive));
    }

    public async Task<StorageDrive?> GetDriveAsync(Guid driveId, bool failIfInvalid = false)
    {
        var driveData = _tableDrives.InDatabaseTransaction
            ? await GetDriveInternal(driveId)
            : ReadPastCache.IsActive
            ? await ReadPastCache.OnceAsync(CacheKeyDrive + driveId, () => GetDriveInternal(driveId))
            : await _driveCache.GetOrSetAsync(
            CacheKeyDrive + driveId,
            _ => GetDriveInternal(driveId),
            CacheTtl,
            EntrySize.Medium,
            RootInvalidationTag);

        if (driveData == null)
        {
            if (failIfInvalid)
            {
                throw new OdinClientException($"Invalid drive id {driveId}", OdinClientErrorCode.InvalidDrive);
            }

            return null;
        }

        return ToStorageDrive(driveData);
    }

    public async Task<PagedResult<StorageDrive>> GetDrivesAsync(PageOptions pageOptions, IOdinContext odinContext)
    {
        Func<StorageDrive, bool> predicate = _ => true;
        if (odinContext.Caller.IsAnonymous)
        {
            predicate = drive => drive.AllowAnonymousReads && drive.OwnerOnly == false;
        }

        var page = await GetDrivesInternalAsync(false, pageOptions, odinContext);
        var storageDrives = page.Results.Where(predicate).ToList();
        var results = new PagedResult<StorageDrive>(pageOptions, 1, storageDrives);
        return results;
    }

    public async Task<PagedResult<StorageDrive>> GetDrivesAsync(GuidId type, PageOptions pageOptions, IOdinContext odinContext)
    {
        Func<StorageDrive, bool> predicate = drive => drive.TargetDriveInfo.Type == type;

        if (odinContext.Caller.IsAnonymous)
        {
            predicate = drive => drive.TargetDriveInfo.Type == type && drive.AllowAnonymousReads && drive.OwnerOnly == false;
        }

        var page = await GetDrivesInternalAsync(false, pageOptions, odinContext);
        var storageDrives = page.Results.Where(predicate).ToList();
        var results = new PagedResult<StorageDrive>(pageOptions, 1, storageDrives);
        return results;
    }

    /// <summary>
    /// The drive an app addresses as <c>{driveSlug}</c> -- the second half of
    /// <c>/apps/{appSlug}/drives/{driveSlug}</c>, once the app slug has been resolved to an id.
    /// Returns null when the app owns no drive by that slug, or when the caller may not see it.
    /// </summary>
    /// <remarks>
    /// Filters the cached all-drives list rather than querying by slug. Drives number in the tens, the
    /// list is already loaded for every other read on this class, and going through it means this
    /// lookup inherits the same archived/owner-only/anonymous filtering as its siblings -- a slug must
    /// not reveal a drive that <see cref="GetDrivesAsync(PageOptions, IOdinContext)"/> would hide.
    ///
    /// The result is single because UNIQUE(identityId, AppId, DriveSlug) makes it so: slugs are unique
    /// per app, not per identity, so feed/news and chat/news are different drives and neither is
    /// ambiguous. A drive with no AppId is unreachable here -- correctly, since an unowned row's slug
    /// is unconstrained (NULLs are distinct in a unique index) and could be claimed twice.
    /// </remarks>
    public async Task<StorageDrive?> GetDriveBySlugAsync(
        Guid appId,
        OdinSlug driveSlug,
        IOdinContext odinContext,
        bool failIfInvalid = false)
    {
        var drive = (await GetDrivesByAppIdAsync(appId, odinContext)).SingleOrDefault(d => d.DriveSlug == driveSlug);

        if (drive == null && failIfInvalid)
        {
            throw new OdinClientException($"No drive '{driveSlug}' on app {appId}", OdinClientErrorCode.InvalidDrive);
        }

        return drive;
    }

    /// <summary>
    /// Every drive owned by an app that the caller may see, for <c>GET /apps/{appSlug}/drives</c>.
    /// </summary>
    /// <remarks>
    /// No type-slug filter: an app owns a handful of drives, so <c>?type=</c> belongs on this result
    /// rather than in a second lookup.
    /// </remarks>
    public async Task<List<StorageDrive>> GetDrivesByAppIdAsync(Guid appId, IOdinContext odinContext)
    {
        var page = await GetDrivesInternalAsync(false, PageOptions.All, odinContext);
        return page.Results.Where(d => d.AppId == appId).ToList();
    }

    public async Task<PagedResult<StorageDrive>> GetAnonymousDrivesAsync(PageOptions pageOptions, IOdinContext odinContext)
    {
        var page = await GetDrivesInternalAsync(false, pageOptions, odinContext);
        var storageDrives = page.Results.Where(drive => drive.AllowAnonymousReads).ToList();
        var results = new PagedResult<StorageDrive>(pageOptions, 1, storageDrives);
        return results;
    }
    
    public async Task<PagedResult<StorageDrive>> GetCdnEnabledDrivesAsync(PageOptions pageOptions, IOdinContext odinContext)
    {
        var page = await GetDrivesInternalAsync(false, pageOptions, odinContext);
        // Never a zero-knowledge drive: the CDN reads as the system, which reaches a drive's own files for its
        // jobs, and a zero-knowledge drive publishes nothing
        var storageDrives = page.Results.Where(drive => drive.IsCdnEnabled() && !drive.IsZeroKnowledge).ToList();
        var results = new PagedResult<StorageDrive>(pageOptions, 1, storageDrives);
        return results;
    }


    private async Task<StorageDriveData?> GetDriveInternal(Guid driveId)
    {
        var record = await _tableDrives.GetAsync(driveId);
        if (record == null)
        {
            return null;
        }

        var drive = ToStorageDriveData(record);
        return drive;
    }

    /// <summary>A new drive's keys: the server's own, or the ones the owner's browser made for a zero-knowledge drive.</summary>
    private readonly record struct NewDriveKeys(
        SymmetricKeyEncryptedAes? LockedCopy,
        SensitiveByteArray? StorageKey,
        EccFullKeyData WriteOnlyKeyPair,
        byte[] EncryptedIdIv,
        byte[] EncryptedIdValue);

    /// <summary>
    /// A new random storage key, locked with <paramref name="lockingKey"/>: the master key (the owner's copy), or an app's
    /// key store key (the copy on the app's grant, for a drive the app creates).
    /// </summary>
    private static NewDriveKeys ServerMadeKeys(Guid id, SensitiveByteArray lockingKey)
    {
        var driveKey = new SymmetricKeyEncryptedAes(lockingKey);
        var storageKey = driveKey.DecryptKeyClone(lockingKey);

        // Minted here because this is the one moment the storage key is guaranteed to be in hand: it is
        // made two lines up.  Later paths can only reach it through a grant that
        // carries it, and the caller who most needs the public half -- a stranger fetching it over peer
        // to deposit -- holds no grant at all, so it cannot be minted on demand for them.
        var writeOnlyKeyPair = DriveWriteOnlyKey.CreateKeyPair(storageKey);
        var (encryptedIdIv, encryptedIdValue) = AesCbc.Encrypt(id.ToByteArray(), storageKey);
        return new NewDriveKeys(driveKey, storageKey, writeOnlyKeyPair, encryptedIdIv, encryptedIdValue);
    }

    /// <summary>
    /// The server never holds a zero-knowledge drive's key: no master-key copy, and the write-only private key only as
    /// the browser locked it with the drive key.
    /// </summary>
    private static NewDriveKeys BrowserMadeKeys(ZkConvertDriveRequest keys) => new(null, null,
        DriveWriteOnlyKey.FromPublicKeyJwk(keys.WriteOnlyPublicKeyJwk), keys.EncryptedIdIv64.FromBase64(),
        keys.EncryptedIdValue64.FromBase64());

    /// <summary>The rule every drive row is written under, by a save and by creation alike.</summary>
    private static void AssertKeyCopies(Guid driveId, DriveSharingModel sharingModel, bool hasMasterKeyCopy,
        bool hasZkCopy, bool hasAppKeyCopy)
    {
        // A zero-knowledge drive's only copy is the browser's
        if (sharingModel.IsZeroKnowledgeDrive() && !hasZkCopy)
        {
            throw new OdinSystemException($"Drive {driveId} is {sharingModel} but has no copy of its key");
        }

        if (sharingModel.IsZeroKnowledgeDrive() && hasAppKeyCopy)
        {
            throw new OdinSystemException($"Drive {driveId} is {sharingModel} but the server holds an app's copy of its key");
        }

        // The model is what says a drive is zero knowledge, so its copies follow: a zero-knowledge drive whose key the
        // server can still open would only pose as one, and a Server Share drive the server holds no key to would fail
        // whatever the server does for it
        // Except a Server Share drive an app created (#2248), which holds its key locked by the app's key store key until
        // the owner is next present and makes the master-key copy from it (AppDriveService.EnsureOwnerKeyCopiesAsync)
        var awaitsOwnerCopy = !sharingModel.IsZeroKnowledgeDrive() && !hasMasterKeyCopy && hasAppKeyCopy;
        if (sharingModel.IsZeroKnowledgeDrive() == hasMasterKeyCopy && !awaitsOwnerCopy)
        {
            throw new OdinSystemException(hasMasterKeyCopy
                ? $"Drive {driveId} is {sharingModel} but the server holds its key"
                : $"Drive {driveId} is {sharingModel} but the server holds no copy of its key");
        }
    }

    private static DrivesRecord ToRecord(StorageDriveData storageDrive)
    {
        AssertKeyCopies(storageDrive.Id, storageDrive.SharingModel, storageDrive.MasterKeyEncryptedStorageKey != null,
            storageDrive.ZkMasterKeyEncryptedStorageKey != null, storageDrive.AppKeyEncryptedStorageKey != null);

        var details = new StorageDriveDetails
        {
            Metadata = storageDrive.Metadata,
            OwnerOnly = storageDrive.OwnerOnly,
            TargetDriveInfo = storageDrive.TargetDriveInfo,
            IsReadonly = storageDrive.IsReadonly,
            AllowAnonymousReads = storageDrive.AllowAnonymousReads,
            AllowSubscriptions = storageDrive.AllowSubscriptions,
            AllowCdn = storageDrive.AllowCdn,
            RequirePayloadHashes = storageDrive.RequirePayloadHashes,
            BlockEnumeration = storageDrive.BlockEnumeration,
            Attributes = storageDrive.Attributes,
            IsArchived = storageDrive.IsArchived,
            AppKeyEncryptedStorageKey = storageDrive.AppKeyEncryptedStorageKey
        };

        var record = new DrivesRecord
        {
            DriveId = storageDrive.Id,
            DriveName = storageDrive.Name,
            DriveType = storageDrive.TargetDriveInfo.Type.Value,
            // Null, not the string "null", on a zero-knowledge drive.
            MasterKeyEncryptedStorageKeyJson = storageDrive.MasterKeyEncryptedStorageKey == null
                ? null
                : OdinSystemSerializer.Serialize(storageDrive.MasterKeyEncryptedStorageKey),
            EncryptedIdIv64 = storageDrive.EncryptedIdIv.ToBase64(),
            EncryptedIdValue64 = storageDrive.EncryptedIdValue.ToBase64(),
            detailsJson = OdinSystemSerializer.Serialize(details),
            StorageKeyCheckValue = storageDrive.TempOriginalDriveId,

            // Columns, not details: UNIQUE(identityId, AppId, DriveSlug) constrains these, and a copy
            // inside detailsJson could drift from what the constraint is enforcing.
            AppId = storageDrive.AppId,
            DriveSlug = storageDrive.DriveSlug,
            DriveTypeSlug = storageDrive.DriveTypeSlug,

            // Must be carried, not rebuilt: this method backs every drive upsert, and omitting the field
            // wrote NULL over the key on any rename, re-mode or archive.  Harmless while nothing minted
            // one; silent key loss now that creation does.
            WriteOnlyKeyPair = DriveWriteOnlyKey.Serialize(storageDrive.WriteOnlyKeyPair),

            // Carried for the same reason: dropping them would turn a zero-knowledge drive back into one
            // with no key at all.
            SharingModel = (int)storageDrive.SharingModel,
            ZkMasterKeyEncryptedStorageKey = storageDrive.ZkMasterKeyEncryptedStorageKey,
            ZkStorageKeyEncryptedWriteOnlyPrivateKey = storageDrive.ZkStorageKeyEncryptedWriteOnlyPrivateKey
        };

        return record;
    }

    private async Task<PagedResult<StorageDrive>> GetDrivesInternalAsync(
        bool enforceSecurity,
        PageOptions pageOptions,
        IOdinContext odinContext)
    {
        async Task<IEnumerable<StorageDriveData>> AllDrivesDataReader(CancellationToken _)
        {
            var (drives, _, _) = await _tableDrives.GetList(int.MaxValue, null);
            // Materialize: this result is handed to the cache, and a deferred Select would re-run the
            // (JSON-deserializing) projection on every enumeration, i.e. on every cache hit.
            return drives.Select(ToStorageDriveData).ToList();
        }

        var allDrivesData = _tableDrives.InDatabaseTransaction
            ? await AllDrivesDataReader(CancellationToken.None)
            : ReadPastCache.IsActive
            ? await ReadPastCache.OnceAsync(CacheKeyAllDrives, () => AllDrivesDataReader(CancellationToken.None))
            : await _driveCache.GetOrSetAsync(
            CacheKeyAllDrives,
            AllDrivesDataReader,
            CacheTtl,
            EntrySize.Medium,
            RootInvalidationTag);

        var allDrives = allDrivesData.Select(ToStorageDrive).ToList();

        // only show archived drives to the owner console
        var shouldFilterArchivedDrive = odinContext?.Caller == null || odinContext.Caller.HasMasterKey == false;
        if (shouldFilterArchivedDrive)
        {
            allDrives = allDrives.Where(d => !d.IsArchived).ToList();
        }

        var caller = odinContext?.Caller;
        if (caller?.IsOwner ?? false)
        {
            return new PagedResult<StorageDrive>(pageOptions, 1, allDrives);
        }

        var level = caller?.SecurityLevel ?? SecurityGroupType.Anonymous;
        if (level == SecurityGroupType.System)
        {
            return new PagedResult<StorageDrive>(pageOptions, 1, allDrives);
        }

        Func<StorageDrive, bool> predicate = drive => drive.OwnerOnly == false;
        if (enforceSecurity)
        {
            if (caller is { IsAnonymous: true }) //default to anonymous
            {
                predicate = drive => drive.AllowAnonymousReads && drive.OwnerOnly == false;
            }
        }

        var result = new PagedResult<StorageDrive>(pageOptions, 1, allDrives.Where(predicate).ToList());
        return result;
    }

    private StorageDriveData ToStorageDriveData(DrivesRecord record)
    {
        var driveDetails = OdinSystemSerializer.Deserialize<StorageDriveDetails>(record.detailsJson);

        var sdd = new StorageDriveData
        {
            Id = record.DriveId,
            Created = record.created,
            TempOriginalDriveId = record.StorageKeyCheckValue,
            Name = record.DriveName,
            TargetDriveInfo = new TargetDrive
            {
                Alias = driveDetails?.TargetDriveInfo.Alias ?? throw new OdinSystemException("driveDetails is null"),
                Type = record.DriveType
            },

            MasterKeyEncryptedStorageKey = record.MasterKeyEncryptedStorageKeyJson == null
                ? null
                : OdinSystemSerializer.Deserialize<SymmetricKeyEncryptedAes>(record.MasterKeyEncryptedStorageKeyJson),

            EncryptedIdIv = record.EncryptedIdIv64.FromBase64(),
            EncryptedIdValue = record.EncryptedIdValue64.FromBase64(),

            Metadata = driveDetails.Metadata,
            OwnerOnly = driveDetails.OwnerOnly,
            IsReadonly = driveDetails.IsReadonly,
            AllowAnonymousReads = driveDetails.AllowAnonymousReads,
            AllowSubscriptions = driveDetails.AllowSubscriptions,
            AllowCdn = driveDetails.AllowCdn,
            RequirePayloadHashes = driveDetails.RequirePayloadHashes,
            BlockEnumeration = driveDetails.BlockEnumeration,
            Attributes = driveDetails.Attributes,
            IsArchived = driveDetails.IsArchived,
            AppKeyEncryptedStorageKey = driveDetails.AppKeyEncryptedStorageKey,

            AppId = record.AppId,
            WriteOnlyKeyPair = DriveWriteOnlyKey.Deserialize(record.WriteOnlyKeyPair),
            DriveSlug = new OdinSlug(record.DriveSlug),
            DriveTypeSlug = new OdinSlug(record.DriveTypeSlug),

            SharingModel = (DriveSharingModel)record.SharingModel,
            ZkMasterKeyEncryptedStorageKey = record.ZkMasterKeyEncryptedStorageKey,
            ZkStorageKeyEncryptedWriteOnlyPrivateKey = record.ZkStorageKeyEncryptedWriteOnlyPrivateKey
        };

        return sdd;
    }

    private StorageDrive ToStorageDrive(StorageDriveData sdd)
    {
        return new StorageDrive(_tenantContext.TenantPathManager, sdd);
    }

}