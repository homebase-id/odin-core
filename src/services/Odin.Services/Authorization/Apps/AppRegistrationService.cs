#nullable enable
using System;
using Odin.Services.Configuration.VersionUpgrade.Version19tov20;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MediatR;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Connection;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Configuration.VersionUpgrade.Version12tov13;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Services.Mediator;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;
using Odin.Services.Util;


namespace Odin.Services.Authorization.Apps
{
    public class AppRegistrationService(
        ExchangeGrantService exchangeGrantService,
        TenantContext tenantContext,
        IMediator mediator,
        IcrKeyService icrKeyService,
        ILogger<AppRegistrationService> logger,
        IdentityDatabase db,
        ClientRegistrationStorage clientRegistrationStorage,
        LegacyDefinitionStore legacyStore,
        OdinContextCache cache,
        CircleDefinitionService circleDefinitionService,
        IDriveManager driveManager,
        // Lazy: it reaches the provisioner, which registers apps through this service
        Lazy<ZeroKnowledgeKeyService> zeroKnowledgeKeys,
        UninstalledApps uninstalledApps,
        ScopedIdentityConnectionFactory scopedConnectionFactory)
        : IAppRegistrationService
    {

        public async Task<RedactedAppRegistration> RegisterAppAsync(AppRegistrationRequest request, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            if (!string.IsNullOrEmpty(request.CorsHostName))
            {
                AppUtil.AssertValidCorsHeader(request.CorsHostName);
            }

            // An app the owner uninstalled is being installed again (#2138)
            var reinstalling = Reserved.IsOptionalPlatformApp(request.AppId) && await uninstalledApps.ContainsAsync(request.AppId);

            // At the slug the request names, a platform app's too: installed again, it may take another (Michael).  A slug
            // the tree gives another app stays that app's (AssignSlugAsync)
            var appSlug = await AssignSlugAsync(request.AppId, request.AppSlug);

            // Registering again would replace the app's keys and cut off its devices (#2039).  Changing what it may do
            // has its own calls, and starting over with new keys is uninstalling it first.
            if (await GetAppRegistrationInternalAsync(request.AppId) != null)
            {
                throw AlreadyRegistered(request.AppId);
            }

            await AssertSigningKeyForPermissionAsync(request.PermissionSet);

            // The app, then what belongs to it, from the request alone, in one transaction: a refused install leaves
            // nothing behind.  The notifications below come after its commit.
            AppRegistration appReg;
            List<Guid> createdCircles;
            // Wide only when the install makes drives or takes the app off the uninstalled list: inside a transaction the
            // reads below skip the caches, and every registration at an identity's setup comes this way
            await using (var installTx = reinstalling || request.OwnDrives is { Count: > 0 }
                             ? await db.BeginStackedTransactionAsync()
                             : null)
            {
                if (reinstalling)
                {
                    // Off the list first: its drives can't be made while it is on it (OwningAppUninstalled)
                    await uninstalledApps.RemoveAsync(request.AppId);
                }

                // Before its drives are made, so this refusal leaves no empty folders behind (a later one does, which a
                // try again reuses: StorageDrive.CreateDirectories)
                await AssertCirclesExistAsync(request.AuthorizedCircles);

                // Its own drives before its grants: a grant can't be issued for a drive that isn't there
                await CreateOwnDrivesAsync(request, odinContext);

                var masterKey = odinContext.Caller.GetMasterKey();
                var keyStoreKey = ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray();
                var (drives, icrKey) = await GrantInputsAsync(request.PermissionSet, request.Drives, odinContext);

                // Before the registration is saved: the install screen is shown once, so a declared circle refused
                // after the save would never be offered again (#1939)
                var declaredCircles = request.Circles ?? [];
                await circleDefinitionService.AssertDeclaredCirclesAsync(declaredCircles, request.AppId, drives,
                    request.PermissionSet!);

                var appGrant = await exchangeGrantService.CreateExchangeGrantAsync(
                    keyStoreKey, request.PermissionSet!, drives, new MasterKeyStorageKeySource(masterKey), masterKey, icrKey);

                //TODO: add check to ensure app name is unique

                appReg = new AppRegistration()
                {
                    AppId = request.AppId,
                    AppSlug = appSlug,
                    Name = request.Name,
                    AppKeyStore = appGrant,

                    CorsHostName = request.CorsHostName,
                    CircleMemberPermissionGrant = request.CircleMemberPermissionGrant,
                    AuthorizedCircles = request.AuthorizedCircles
                };

                await using (var tx = await db.BeginStackedTransactionAsync())
                {
                    // Insert only: a registration made since the checks above is refused by the database, not replaced.
                    // Either unique key refuses it, so say which.
                    if (!await db.AppRegistrations.TryInsertAsync(ToRecord(appReg)))
                    {
                        throw await GetAppRegistrationInternalAsync(request.AppId) != null
                            ? AlreadyRegistered(request.AppId)
                            : new OdinClientException($"The app slug '{appSlug}' was just taken by another app",
                                OdinClientErrorCode.IdAlreadyExists);
                    }

                    // After the save: a circle's owning app must exist.
                    createdCircles = await circleDefinitionService.CreateDeclaredCirclesAsync(declaredCircles, request.AppId);
                    tx.Commit();
                }

                // Other apps (Chat) get no grants on its drives here: theirs come at the identity's setup, and after
                // that only as their own clients ask (Michael)
                installTx?.Commit();
            }

            foreach (var circleId in createdCircles)
            {
                await mediator.Publish(new CircleDefinitionChangedNotification
                {
                    OdinContext = odinContext,
                    CircleId = circleId,
                    Change = CircleDefinitionChangeType.Created,
                });
            }

            await NotifyAppChanged(null, appReg, odinContext);
            return appReg.Redacted();
        }

        public async Task UpdateAppPermissionsAsync(UpdateAppPermissionsRequest request, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            var appReg = await this.GetAppRegistrationInternalAsync(request.AppId);
            if (null == appReg)
            {
                throw new OdinClientException("Invalid AppId", OdinClientErrorCode.AppNotRegistered);
            }

            // Only when it is given: an app that holds it keeps it through any other change
            if (!appReg.MaySignDocuments())
            {
                await AssertSigningKeyForPermissionAsync(request.PermissionSet);
            }

            var masterKey = odinContext.Caller.GetMasterKey();
            var keyStoreKey = appReg.AppKeyStore.MasterKeyEncryptedKeyStoreKey.DecryptKeyClone(masterKey);
            var (drives, icrKey) = await GrantInputsAsync(request.PermissionSet, request.Drives, odinContext);

            // The same key store key, which the app's devices hold, kept as it is stored rather than locked again
            var lockedKeyStoreKey = appReg.AppKeyStore.MasterKeyEncryptedKeyStoreKey;
            appReg.AppKeyStore = await exchangeGrantService.CreateExchangeGrantAsync(keyStoreKey, request.PermissionSet!, drives,
                new MasterKeyStorageKeySource(masterKey), masterKey: null, icrKey);
            appReg.AppKeyStore.MasterKeyEncryptedKeyStoreKey = lockedKeyStoreKey;

            await SaveAsync(appReg);

            await AppGrantsChangedAsync(request.AppId);
        }

        /// <summary>
        /// <paramref name="appId"/> widens its own grants on drives it owns to what <paramref name="declared"/> lists: the
        /// permission it holds and the declared one, or the declared one where it holds none.  Only ever widens, and never
        /// on another app's drive, so no owner step.  A widening that adds Read the app holds no key for (its grant carries
        /// no copy, or the drive is zero knowledge) is left for the owner (<see cref="RestoreDriveGrantsResult.NeedTheOwner"/>).  The caller holds the app's
        /// lock (<c>AppDriveService.RestoreGrantsAsync</c>) when it <paramref name="writes"/>; without, it only says what it
        /// would do.
        /// </summary>
        internal async Task<RestoreDriveGrantsResult> RestoreOwnDriveGrantsAsync(Guid appId,
            IReadOnlyCollection<PermissionedDrive> declared, bool writes)
        {
            var appReg = await GetAppRegistrationInternalAsync(appId) ??
                         throw new OdinClientException("Invalid AppId", OdinClientErrorCode.AppNotRegistered);
            var grants = appReg.AppKeyStore.DriveGrants ??= [];
            var result = new RestoreDriveGrantsResult();

            foreach (var want in declared)
            {
                var drive = await driveManager.GetDriveAsync(want.Drive.Alias);
                if (drive == null || !CallingApp.Owns(drive.AppId, appId))
                {
                    continue;
                }

                var held = grants.Where(g => g.DriveId == drive.Id).ToList();
                var heldPermission = held.Aggregate(DrivePermission.None, (p, g) => p | g.PermissionedDrive.Permission);
                if (heldPermission.WidenedTo(want.Permission) is not { } permission)
                {
                    continue;
                }

                // The permission changes, the key copy and the owner's read window stay: the app can open no key it doesn't
                // already hold.  So what it adds may not need a key it lacks: on a drive whose key it holds no copy of, or a
                // zero-knowledge one, whose copy only the owner's browser seals
                var widened = new PermissionedDrive
                {
                    Drive = drive.TargetDriveInfo,
                    Permission = permission,
                    TemporalReadWindowSeconds = TemporalRead.WindowKept(held.Select(g => g.PermissionedDrive).ToList(),
                        want.TemporalReadWindowSeconds)
                };
                var key = held.Select(g => g.KeyStoreKeyEncryptedStorageKey).FirstOrDefault(k => k != null);
                if (StorageDrive.PermissionNeedsKey(permission & ~heldPermission) && (drive.IsZeroKnowledge || key == null))
                {
                    result.NeedTheOwner.Add(widened);
                    continue;
                }

                grants.RemoveAll(g => g.DriveId == drive.Id);
                grants.Add(new DriveGrant { DriveId = drive.Id, KeyStoreKeyEncryptedStorageKey = key, PermissionedDrive = widened });
                result.Widened.Add(widened);
            }

            if (writes && result.Widened.Count > 0)
            {
                await SaveAsync(appReg);
                await AppGrantsChangedAsync(appId);
            }

            return result;
        }

        /// <summary>
        /// <paramref name="appId"/> gives up its own grants on <paramref name="driveIds"/>: only ever removes, so no owner
        /// step.  Skipped: one it holds no grant on, a drive it owns, the transient drive its peer sends go through, and
        /// one a circle of its own grants, which it could no longer change.  What it hands its circles' members stays as
        /// the owner set it.  The caller holds the app's lock (<c>AppDriveService.DropGrantsAsync</c>).
        /// </summary>
        internal async Task DropOwnDriveGrantsAsync(Guid appId, IReadOnlyCollection<Guid> driveIds)
        {
            var appReg = await GetAppRegistrationInternalAsync(appId) ??
                         throw new OdinClientException("Invalid AppId", OdinClientErrorCode.AppNotRegistered);
            var circlesGrant = (await circleDefinitionService.GetCirclesAsync())
                .Where(c => c.AppId == appId)
                .SelectMany(c => c.DriveGrants ?? [])
                .Select(g => g.PermissionedDrive.Drive.Alias.Value)
                .ToHashSet();

            var dropped = new HashSet<Guid>();
            foreach (var driveId in (appReg.AppKeyStore.DriveGrants ?? []).Select(g => g.DriveId).Where(driveIds.Contains))
            {
                if (!SystemDriveConstants.IsTransientTempDrive(driveId) && !circlesGrant.Contains(driveId) &&
                    !CallingApp.Owns((await driveManager.GetDriveAsync(driveId))?.AppId, appId))
                {
                    dropped.Add(driveId);
                }
            }

            if (dropped.Count == 0)
            {
                return;
            }

            appReg.AppKeyStore.DriveGrants!.RemoveAll(g => dropped.Contains(g.DriveId));

            await SaveAsync(appReg);
            await AppGrantsChangedAsync(appId);
        }

        public async Task UpdateAuthorizedCirclesAsync(UpdateAuthorizedCirclesRequest request, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            var oldRegistration = await this.GetAppRegistrationInternalAsync(request.AppId);
            if (null == oldRegistration)
            {
                throw new OdinClientException("Invalid AppId", OdinClientErrorCode.AppNotRegistered);
            }

            // Only the circles this request adds: a registration may already hold one that is gone (a retired
            // system circle, a deleted circle), and the version upgrades pass stored lists back through here
            await AssertCirclesExistAsync(request.AuthorizedCircles?.Except(oldRegistration.AuthorizedCircles ?? []));

            var updatedAppReg = new AppRegistration()
            {
                AppId = oldRegistration.AppId,
                AppSlug = oldRegistration.AppSlug, // immutable; other identities address the app by it
                Name = oldRegistration.Name,
                AppKeyStore = oldRegistration.AppKeyStore,
                CorsHostName = oldRegistration.CorsHostName,
                ZkMasterKeyEncryptedAppKey = oldRegistration.ZkMasterKeyEncryptedAppKey,
                ZkAppKeyEncryptedStorageKeys = oldRegistration.ZkAppKeyEncryptedStorageKeys,
                ZkAppKeyEncryptedSigningPrivateKey = oldRegistration.ZkAppKeyEncryptedSigningPrivateKey,

                CircleMemberPermissionGrant = request.CircleMemberPermissionGrant,
                AuthorizedCircles = request.AuthorizedCircles
            };

            // Saved and reconciled together (#2000): the reconcile (CircleNetworkService, the notification's handler)
            // stacks on this transaction, so if it fails the registration is not left authorizing circles whose
            // members never got the grant
            await using (var tx = await db.BeginStackedTransactionAsync())
            {
                await SaveAsync(updatedAppReg);

                //TODO: consider optimize by checking if anything actually changed before calling notify app changed
                await NotifyAppChanged(oldRegistration, updatedAppReg, odinContext);
                tx.Commit();
            }

            await AppGrantsChangedAsync(request.AppId);
        }

        /// <summary>
        /// Creates the drives the request says the app owns, but those already there, which are left as they are.
        /// </summary>
        /// <remarks>
        /// Only the app's own: a drive named for another app, or one the platform's tree gives another app, is refused,
        /// as when an app creates a drive itself (<c>DriveManager.CreateDriveLockedByAppAsync</c>).  Made as the
        /// request says, a pre-installed app's included, and with none of what creating a browser-made drive by itself
        /// sets off (<c>Provisioner.EnsureAppOfBrowserMadeDriveAsync</c>): that would register the app from the server's
        /// own definition before this request could.
        /// <para>
        /// But a core app's drive (<c>Reserved.IsCoreAppDrive</c>), which the server decides for (#2418): one that isn't
        /// there is refused, never created, whatever sharing model the request gives it.  So an older Chat build
        /// signing in before the owner's browser made the Chat drive can't create it Server Share; the owner's next
        /// password login makes it, and registers Chat with it.
        /// </para>
        /// </remarks>
        private async Task CreateOwnDrivesAsync(AppRegistrationRequest request, IOdinContext odinContext)
        {
            foreach (var drive in request.OwnDrives ?? [])
            {
                if (drive?.TargetDrive?.IsValid() != true)
                {
                    throw new OdinClientException("A drive the app owns needs its target drive", OdinClientErrorCode.ArgumentError);
                }

                DriveManager.AssertAppMayCreate(drive, request.AppId, systemDrives: true);
                if (await driveManager.GetDriveAsync(drive.TargetDrive.Alias) is { } there)
                {
                    // Another's drive isn't the app's own: it is granted only as Drives asks, not taken over here
                    if (there.AppId != request.AppId.Value)
                    {
                        throw new OdinSecurityException(
                            $"App {request.AppId} can't count drive {drive.TargetDrive.Alias} as its own: it is app {there.AppId}'s");
                    }

                    if (there.TargetDriveInfo != drive.TargetDrive)
                    {
                        throw new OdinClientException(
                            $"The app's drive {drive.TargetDrive.Alias} is there with another type, {there.TargetDriveInfo.Type}",
                            OdinClientErrorCode.InvalidDrive);
                    }

                    continue;
                }

                if (Reserved.IsCoreAppDrive(drive.TargetDrive.Alias.Value))
                {
                    throw new OdinClientException(
                        $"Drive {drive.TargetDrive.Alias} is a core app's and isn't there yet: an install doesn't create it, " +
                        "the server or the owner's browser at a password login does",
                        OdinClientErrorCode.InvalidDrive);
                }

                drive.AppId = request.AppId;
                _ = drive.SharingModel.IsZeroKnowledgeDrive()
                    ? await zeroKnowledgeKeys.Value.CreateZeroKnowledgeDriveAsync(drive, odinContext, completeItsBuiltInApp: false)
                    : await driveManager.CreateDriveAsync(drive, odinContext);
            }
        }

        /// <summary>
        /// An app may only be authorized for circles this identity has (#2001). A retired system circle (Confirmed
        /// Connections, Auto Connections, deleted by #1809) has no members to reconcile, so authorizing it silently
        /// grants nothing; it is refused with a pointer to app-owned circles instead.
        /// </summary>
        private async Task AssertCirclesExistAsync(IEnumerable<Guid>? circleIds)
        {
            foreach (var circleId in (circleIds ?? []).Distinct())
            {
                if (await circleDefinitionService.GetCircleAsync(circleId) is { } circle)
                {
                    // Its member would get the app's grant through it, and an individual circle grants nothing
                    // (docs/file-access.md, "Sharing with one person")
                    if (circle.Designation == CircleDesignation.Individual)
                    {
                        throw new OdinClientException($"Circle {circleId} is an individual circle, which grants nothing, an app's grant included",
                            OdinClientErrorCode.ArgumentError);
                    }

                    continue;
                }

                throw new OdinClientException(
                    V19ToV20VersionMigrationService.RetiredSystemCircleIds.Contains(circleId)
                        ? $"Circle {circleId} was retired (Confirmed Connections and Auto Connections no longer exist); " +
                          "an app that wants to reach people should own a circle and add them to it"
                        : $"Circle {circleId} does not exist",
                    OdinClientErrorCode.CircleNotFound);
            }
        }

        public async Task<(ClientAccessToken cat, string corsHostName)> RegisterClientAsync(GuidId appId, string friendlyName,
            IOdinContext odinContext, string? zkAppKeyId = null)
        {
            odinContext.Caller.AssertHasMasterKey();

            var appReg = await this.GetAppRegistrationInternalAsync(appId);
            if (appReg == null)
            {
                throw new OdinClientException("App must be registered to add a client", OdinClientErrorCode.AppNotRegistered);
            }

            var masterKey = odinContext.Caller.GetMasterKey();
            var (accessRegistration, cat) =
                await exchangeGrantService.CreateClientAccessToken(appReg.AppKeyStore, masterKey, ClientTokenType.App);

            var appClient = new AppClientRegistration(odinContext.Tenant, appId, friendlyName, accessRegistration)
            {
                ZkAppKeyId = zkAppKeyId
            };
            await SaveClientAsync(appClient);
            return (cat, appReg.CorsHostName);
        }

        public async Task<RedactedAppRegistration?> GetAppRegistration(GuidId appId, IOdinContext odinContext)
        {
            var result = await GetAppRegistrationInternalAsync(appId);
            return result?.Redacted();
        }

        public async Task<RedactedAppRegistration> GetRegisteredAppOrThrowAsync(GuidId appId, IOdinContext odinContext)
        {
            return await GetAppRegistration(appId, odinContext)
                   ?? throw new OdinClientException($"No app is registered with id {appId}",
                       OdinClientErrorCode.AppNotRegistered);
        }

        /// <summary>
        /// The app addressed as <c>{appSlug}</c> -- the first half of
        /// <c>/apps/{appSlug}/drives/{driveSlug}</c>.  Null when no app holds that slug.
        /// </summary>
        /// <remarks>
        /// Served by UNIQUE(identityId, AppSlug), so the result is single by construction.
        ///
        /// No pre-v13 fallback, unlike <see cref="GetAppRegistrationInternalAsync"/>: slugs are a
        /// column and only exist on rows, so a legacy blob registration has nothing to match on.  An
        /// identity that has not run the v13 migration simply has no slug-addressable apps, which is
        /// the truth rather than a gap.
        /// </remarks>
        public async Task<RedactedAppRegistration?> GetAppRegistrationBySlugAsync(OdinSlug appSlug, IOdinContext odinContext)
        {
            // A request that left the slug out names no app (a peer's by-slug lookup is a 404, not a 500)
            if (!appSlug.HasValue)
            {
                return null;
            }

            var record = await db.AppRegistrations.GetByAppSlugAsync(appSlug);
            return record == null ? null : FromRecord(record).Redacted();
        }

        public Task<IOdinContext?> GetAppPermissionContextAsync(ClientAuthenticationToken token, IOdinContext odinContext) =>
            cache.GetOrAddContextAsync(token, () => BuildAppPermissionContextAsync(token, odinContext));

        public async Task<IOdinContext?> BuildAppPermissionContextAsync(ClientAuthenticationToken token, IOdinContext odinContext)
        {
            var (appClient, appReg) = await ValidateClientAuthTokenAsync(token);

            if (null == appClient || null == appReg)
            {
                throw new OdinSecurityException("Invalid token");
            }

            var accessReg = appClient.ServerHalfOfClientKey;

            if (!string.IsNullOrEmpty(appReg.CorsHostName))
            {
                //just in case something changed in the db record
                AppUtil.AssertValidCorsHeader(appReg.CorsHostName);
            }

            var grantDictionary = new Dictionary<Guid, KeyStore>
            {
                { ByteArrayUtil.ReduceSHA256Hash("app_exchange_grant"), appReg.AppKeyStore }
            };

            //Note: isOwner = true because we passed ValidateClientAuthToken for an ap token above 
            var permissionContext = await exchangeGrantService.CreatePermissionContext(
                token,
                grantDictionary,
                accessReg,
                odinContext,
                includeAnonymousDrives: true);

            var (zkDriveKeys, zkDriveIds) = await GetZkDrivesAsync(appReg);
            var dotYouContext = new OdinContext()
            {
                Tenant = tenantContext.HostOdinId,
                Caller = new CallerContext(
                    odinId: tenantContext.HostOdinId,
                    masterKey: null,
                    securityLevel: SecurityGroupType.Owner,
                    odinClientContext: new OdinClientContext()
                    {
                        ClientIdOrDomain = appReg.Name,
                        CorsHostName = appReg.CorsHostName,
                        AccessRegistrationId = accessReg.Id,
                        AppId = appReg.AppId,
                        DevicePushNotificationKey = null,
                        ZkDriveKeys = zkDriveKeys,
                        ZkDriveIds = zkDriveIds,
                        HoldsZkAppKey = appClient.HoldsZkAppKeyOf(appReg),
                        // Only an app that may sign has one: a copy is never kept without the permission (SaveAsync)
                        ZkAppKeyEncryptedSigningPrivateKey = appReg.ZkAppKeyEncryptedSigningPrivateKey
                    })
            };

            dotYouContext.SetPermissionContext(permissionContext);
            return dotYouContext;
        }

        /// <summary>The device and the app a token is for; both null when the token isn't valid.</summary>
        private async Task<(AppClientRegistration? appClient, AppRegistration? appReg)> ValidateClientAuthTokenAsync(
            ClientAuthenticationToken authToken)
        {
            var appClient = await clientRegistrationStorage.GetAsync<AppClientRegistration>(authToken.Id);
            if (null == appClient)
            {
                logger.LogDebug("null app client");
                return (null, null);
            }

            var appReg = await this.GetAppRegistrationInternalAsync(appClient.AppId);

            if (null == appReg || null == appReg.AppKeyStore)
            {
                logger.LogDebug("null app registration or app registration grant");
                return (null, null);
            }

            if (appClient.ServerHalfOfClientKey.IsRevoked || appReg.AppKeyStore.IsRevoked)
            {
                logger.LogDebug("app client or app is revoked");
                return (null, null);
            }

            return (appClient, appReg);
        }

        /// <summary>
        /// The zero-knowledge drives the app is granted, reading or writing (shown on its grants, never deciding what it
        /// may read), and its locked keys to those it has a copy for (a copy lives only as long as the grant that reads
        /// the drive, <see cref="SaveAsync"/>), with each drive's locked write-only private key
        /// (docs/zero-knowledge-drive-api-plan.md, steps 3 and 4).  One pass, one drive lookup each; null for none.
        /// </summary>
        private async Task<(IReadOnlyDictionary<Guid, ZkAppDriveKey>? Keys, IReadOnlySet<Guid>? DriveIds)> GetZkDrivesAsync(
            AppRegistration appReg)
        {
            // A copy goes with the grant that reads its drive (SaveAsync), so the grants cover every copy
            var keys = new Dictionary<Guid, ZkAppDriveKey>();
            var ids = new HashSet<Guid>();
            foreach (var driveId in appReg.AppKeyStore?.DriveGrants?.Select(g => g.DriveId).Distinct() ?? [])
            {
                if (await driveManager.GetDriveAsync(driveId) is not { IsZeroKnowledge: true } drive)
                {
                    continue;
                }

                ids.Add(driveId);
                if (appReg.ZkAppKeyEncryptedStorageKeys?.TryGetValue(driveId, out var locked) == true)
                {
                    keys[driveId] = new ZkAppDriveKey(locked, drive.ZkStorageKeyEncryptedWriteOnlyPrivateKey);
                }
            }

            return (keys.Count > 0 ? keys : null, ids.Count > 0 ? ids : null);
        }

        /// <summary>
        /// The drives whose key the app holds a copy of once they are zero knowledge: those it is granted reading, as
        /// <see cref="StorageDrive.PermissionNeedsKey"/> says.  Only writing deposits (sealed to the drive's public key).
        /// </summary>
        private static IEnumerable<Guid> KeyedDriveIds(AppRegistration appReg) =>
            appReg.AppKeyStore?.DriveGrants?
                .Where(g => StorageDrive.PermissionNeedsKey(g.PermissionedDrive.Permission))
                .Select(g => g.DriveId).Distinct() ?? [];

        /// <summary>The id of the app's zero-knowledge key, which the consent page checks the key it sealed against.</summary>
        public async Task<string?> GetZkAppKeyIdAsync(GuidId appId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            var appReg = await GetAppRegistrationInternalAsync(appId)
                         ?? throw new OdinClientException("Invalid AppId", OdinClientErrorCode.AppNotRegistered);
            return AppRegistration.ZkAppKeyId(appReg.ZkMasterKeyEncryptedAppKey);
        }

        //

        public async Task<List<ZkAppKeysResponse>> GetZkAppKeysAsync(IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            var result = new List<ZkAppKeysResponse>();
            foreach (var appReg in await GetAllAppRegistrationsInternalAsync())
            {
                var drives = new List<ZkAppDrive>();
                foreach (var driveId in KeyedDriveIds(appReg))
                {
                    if (await driveManager.GetDriveAsync(driveId) is { } drive)
                    {
                        drives.Add(new ZkAppDrive
                        {
                            DriveId = driveId,
                            IsZeroKnowledge = drive.IsZeroKnowledge,
                            ZkMasterKeyEncryptedStorageKey = drive.IsZeroKnowledge ? drive.ZkMasterKeyEncryptedStorageKey : null,
                            HasAppCopy = appReg.ZkAppKeyEncryptedStorageKeys?.ContainsKey(driveId) == true
                        });
                    }
                }

                result.Add(new ZkAppKeysResponse
                {
                    AppId = appReg.AppId,
                    AppSlug = appReg.AppSlug.ToString(),
                    ZkMasterKeyEncryptedAppKey = appReg.ZkMasterKeyEncryptedAppKey,
                    Drives = drives,
                    MaySignDocuments = appReg.MaySignDocuments(),
                    HasSigningKeyCopy = appReg.ZkAppKeyEncryptedSigningPrivateKey != null
                });
            }

            return result;
        }

        public async Task SaveZkAppKeysAsync(ZkAppKeysRequest request, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            request.Validate();

            var appReg = await GetAppRegistrationInternalAsync(request.AppId)
                         ?? throw new OdinClientException("Invalid AppId", OdinClientErrorCode.AppNotRegistered);

            foreach (var driveId in request.ZkAppKeyEncryptedStorageKeys.Keys)
            {
                if (await driveManager.GetDriveAsync(driveId) is not { IsZeroKnowledge: true })
                {
                    throw new OdinClientException($"Drive {driveId} is not zero knowledge", OdinClientErrorCode.ZkDriveNotGrantedToApp);
                }
            }

            ApplyZkAppKeys(appReg, request);
            if (request.ZkAppKeyEncryptedSigningPrivateKey != null)
            {
                await ApplySigningKeyCopyAsync(appReg, request.ZkAppKeyEncryptedSigningPrivateKey);
            }

            await SaveAsync(appReg);
            await AppGrantsChangedAsync(request.AppId);
        }

        /// <summary>
        /// <see cref="PermissionKeys.SignDocuments"/> is given only on an identity whose browser has stored a signing
        /// key, so no app holds the right to sign with nothing to sign with.
        /// </summary>
        private async Task AssertSigningKeyForPermissionAsync(PermissionSet? permissionSet)
        {
            if (permissionSet?.HasKey(PermissionKeys.SignDocuments) == true && !await zeroKnowledgeKeys.Value.HasSigningKeyAsync())
            {
                throw new OdinClientException(
                    "The identity has no signing key, so no app can be given the permission to sign documents",
                    OdinClientErrorCode.ArgumentError);
            }
        }

        /// <summary>
        /// Sets an app's copy of the identity's signing private key, locked by the browser with the app's zero-knowledge
        /// key and stored as given: only for an app that holds <see cref="PermissionKeys.SignDocuments"/> and has its
        /// zero-knowledge key, and only once the identity has a signing key to copy.
        /// </summary>
        private async Task ApplySigningKeyCopyAsync(AppRegistration appReg, string lockedCopy)
        {
            if (!appReg.MaySignDocuments())
            {
                throw new OdinClientException($"App {appReg.AppId} may not sign documents, so gets no copy of the signing key",
                    OdinClientErrorCode.ArgumentError);
            }

            if (appReg.ZkMasterKeyEncryptedAppKey == null)
            {
                throw new OdinClientException($"App {appReg.AppId} has no zero-knowledge key to lock the signing key with",
                    OdinClientErrorCode.ZkAppKeyMissing);
            }

            if (!await zeroKnowledgeKeys.Value.HasSigningKeyAsync())
            {
                // Not ZeroKnowledgeKeysNotSet: that tells the browser to make its zero-knowledge keys, which it may well have
                throw new OdinClientException("The identity has no signing key to give an app a copy of",
                    OdinClientErrorCode.ArgumentError);
            }

            appReg.ZkAppKeyEncryptedSigningPrivateKey = lockedCopy;
        }

        /// <summary>
        /// Converting a drive that keeps its key, in the conversion's transaction: each app reading it gets its copy of
        /// the drive's key, locked with its zero-knowledge key, and every app's grant on it loses the key the server
        /// could open, keeping its permission (docs/zero-knowledge-drive-api-plan.md, 3.3).  Every app reading the drive
        /// must get a copy, so none is cut off.
        /// </summary>
        public async Task SetZkAppKeysForConversionAsync(Guid driveId, IReadOnlyCollection<ZkAppKeysRequest> requests,
            IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            var byApp = requests.ToDictionary(r => r.AppId);
            foreach (var appReg in await GetAllAppRegistrationsInternalAsync())
            {
                var keyRemoved = DriveGrant.RemoveStorageKey(appReg.AppKeyStore?.DriveGrants, driveId);
                if (!KeyedDriveIds(appReg).Contains(driveId))
                {
                    if (keyRemoved)
                    {
                        await SaveAsync(appReg);
                    }

                    continue;
                }

                if (!byApp.Remove(appReg.AppId, out var request) || !request.ZkAppKeyEncryptedStorageKeys.ContainsKey(driveId))
                {
                    throw new OdinClientException($"App {appReg.AppId} is granted drive {driveId} and needs its copy of the key",
                        OdinClientErrorCode.ZkAppKeyMissing);
                }

                // Only the drive being converted: any other drive's copy, and a copy of the signing key, go through
                // SaveZkAppKeysAsync, which checks the drive is zero knowledge and the app may sign
                if (request.ZkAppKeyEncryptedStorageKeys.Count != 1 || request.ZkAppKeyEncryptedSigningPrivateKey != null)
                {
                    throw new OdinClientException($"A conversion carries only the copy of drive {driveId}", OdinClientErrorCode.ArgumentError);
                }

                ApplyZkAppKeys(appReg, request);
                await SaveAsync(appReg);
            }

            if (byApp.Count > 0)
            {
                throw new OdinClientException($"App {byApp.Keys.First()} isn't granted drive {driveId}",
                    OdinClientErrorCode.ZkDriveNotGrantedToApp);
            }

            await AppGrantsChangedAsync();
        }

        /// <summary>
        /// Sets what the browser locked for an app: its zero-knowledge key only when it has none (replacing it would
        /// strand every copy locked with the old one), and a copy of the key of each drive the app is granted.
        /// </summary>
        private static void ApplyZkAppKeys(AppRegistration appReg, ZkAppKeysRequest request)
        {
            if (request.ZkMasterKeyEncryptedAppKey != null && request.ZkMasterKeyEncryptedAppKey != appReg.ZkMasterKeyEncryptedAppKey)
            {
                if (appReg.ZkMasterKeyEncryptedAppKey != null)
                {
                    throw new OdinClientException($"App {appReg.AppId} already has a zero-knowledge key", OdinClientErrorCode.ZkAppKeyAlreadySet);
                }

                appReg.ZkMasterKeyEncryptedAppKey = request.ZkMasterKeyEncryptedAppKey;
            }

            if (request.ZkAppKeyEncryptedStorageKeys.Count == 0)
            {
                return;
            }

            if (appReg.ZkMasterKeyEncryptedAppKey == null)
            {
                throw new OdinClientException($"App {appReg.AppId} has no zero-knowledge key to lock drive keys with",
                    OdinClientErrorCode.ZkAppKeyMissing);
            }

            var granted = KeyedDriveIds(appReg).ToHashSet();
            appReg.ZkAppKeyEncryptedStorageKeys ??= new Dictionary<Guid, string>();
            foreach (var (driveId, locked) in request.ZkAppKeyEncryptedStorageKeys)
            {
                if (!granted.Contains(driveId))
                {
                    throw new OdinClientException($"App {appReg.AppId} isn't granted drive {driveId}", OdinClientErrorCode.ZkDriveNotGrantedToApp);
                }

                appReg.ZkAppKeyEncryptedStorageKeys[driveId] = locked;
            }
        }

        /// <summary>A drive's key changed: every app's copy locks the old one, and the backfill makes new ones.</summary>
        public Task RemoveZkDriveCopiesAsync(Guid driveId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            return UpdateAllAppsAsync(appReg => appReg.ZkAppKeyEncryptedStorageKeys?.Remove(driveId) == true);
        }

        /// <summary>
        /// A signing key is stored on an identity that had none: an app's copy left from an earlier key (one a reset with
        /// today's master key forgot) locks that key, so it goes.  Nothing takes its place here: after such a reset the
        /// app's zero-knowledge key is still locked by the forgotten zero-knowledge master key, so the app has no copy
        /// until the owner's browser can open that app's key again.
        /// </summary>
        public Task RemoveSigningKeyCopiesAsync(IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            return UpdateAllAppsAsync(appReg =>
            {
                var had = appReg.ZkAppKeyEncryptedSigningPrivateKey != null;
                appReg.ZkAppKeyEncryptedSigningPrivateKey = null;
                return had;
            });
        }

        /// <summary>The app's registration with its keys, for the owner's catch-up on a drive it created (#2248).</summary>
        internal Task<AppRegistration?> GetAppRegistrationForKeysAsync(Guid appId) => GetAppRegistrationInternalAsync(appId);

        /// <summary>
        /// Puts a drive of the app's on its own grant (#2248), the drive's key locked by the app's key store key.  Called in
        /// the creation's transaction, whose new drive's notification resets the cached contexts once it commits
        /// (OwnerAuthenticationService); a caller with no new drive calls <see cref="AppGrantsChangedAsync"/> itself (the
        /// v22 → v23 upgrade).
        /// </summary>
        internal async Task AddCreatedDriveGrantAsync(Guid appId, DriveGrant grant)
        {
            var appReg = await GetAppRegistrationInternalAsync(appId)
                         ?? throw new OdinClientException("Invalid AppId", OdinClientErrorCode.AppNotRegistered);

            appReg.AppKeyStore.DriveGrants ??= [];
            appReg.AppKeyStore.DriveGrants.Add(grant);
            await SaveAsync(appReg);
        }

        public async Task<List<RedactedAppRegistration>> GetAppsGrantingCircleAsync(Guid circleId, IOdinContext odinContext)
        {
            var allApps = await GetRegisteredAppsInternalAsync();
            return allApps.Where(reg => reg.AuthorizedCircles?.Any(c => c == circleId) ?? false).ToList();
        }

        /// <summary>
        /// The owner revokes an app; never a core app (<see cref="CoreApps"/>).
        /// </summary>
        public async Task RevokeAppAsync(GuidId appId, IOdinContext odinContext)
        {
            if (Reserved.IsSystemApp(appId))
            {
                throw new OdinClientException("A core app cannot be revoked");
            }

            await MarkRevokedAsync(appId);
        }

        /// <summary>
        /// Revokes an app, core or not.  Not the owner's: for keeping a revocation that is already there, which rewriting
        /// an app's grant lifts (<see cref="Provisioner"/>, the version upgrades).
        /// </summary>
        internal async Task MarkRevokedAsync(Guid appId)
        {
            var appReg = await this.GetAppRegistrationInternalAsync(appId);
            if (null == appReg)
            {
                // Nothing to revoke. The old blob store accepted a null here and wrote a row whose
                // payload was the literal "null"; the table cannot express that, and should not.
                return;
            }

            //TODO: do we do anything with storage DEK here?
            appReg.AppKeyStore.IsRevoked = true;

            //TODO: revoke all clients? or is the one flag enough?

            await SaveAsync(appReg);

            await AppGrantsChangedAsync(appId);
        }

        public async Task RemoveAppRevocationAsync(GuidId appId, IOdinContext odinContext)
        {
            var appReg = await this.GetAppRegistrationInternalAsync(appId);
            if (null == appReg)
            {
                // Nothing to revoke. The old blob store accepted a null here and wrote a row whose
                // payload was the literal "null"; the table cannot express that, and should not.
                return;
            }

            //TODO: do we do anything with storage DEK here?
            appReg.AppKeyStore.IsRevoked = false;

            await SaveAsync(appReg);

            await AppGrantsChangedAsync(appId);
        }

        public async Task<GuidId?> GetCallingAppIdAsync(IOdinContext odinContext)
        {
            var accessRegistrationId = odinContext.Caller.OdinClientContext?.AccessRegistrationId;
            if (accessRegistrationId == null)
            {
                return null;
            }

            var client = await clientRegistrationStorage.GetAsync<AppClientRegistration>(accessRegistrationId);
            return client?.AppId;
        }

        public async Task<List<RegisteredAppClientResponse>> GetRegisteredClientsAsync(GuidId appId, IOdinContext odinContext)
        {
            var list = await clientRegistrationStorage.GetByTypeAndCategoryIdAsync<AppClientRegistration>(AppClientRegistration.CatType,
                appId);
            var appReg = await GetAppRegistrationInternalAsync(appId);
            var resp = list.Where(appClient => appClient.AppId == appId).Select(appClient => new RegisteredAppClientResponse()
            {
                HoldsZkAppKey = appReg != null && appClient.HoldsZkAppKeyOf(appReg),
                AppId = appClient.AppId,
                AccessRegistrationId = appClient.ServerHalfOfClientKey.Id,
                FriendlyName = appClient.FriendlyName,
                IsRevoked = appClient.ServerHalfOfClientKey.IsRevoked,
                Created = appClient.ServerHalfOfClientKey.Created,
                AccessRegistrationClientType = appClient.ServerHalfOfClientKey.AccessRegistrationClientType
            }).ToList();

            return resp;
        }

        public async Task RevokeClientAsync(GuidId accessRegistrationId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            var client = await clientRegistrationStorage.GetAsync<AppClientRegistration>(accessRegistrationId);

            if (null == client)
            {
                throw new OdinClientException("Invalid access reg id", OdinClientErrorCode.InvalidAccessRegistrationId);
            }

            client.ServerHalfOfClientKey.IsRevoked = true;
            await SaveClientAsync(client);
        }

        /// <summary>
        /// Deletes the current client calling into the system.  This is used to 'logout' an app
        /// </summary>
        public async Task DeleteCurrentAppClientAsync(IOdinContext odinContext)
        {
            var context = odinContext;
            var accessRegistrationId = context.Caller.OdinClientContext?.AccessRegistrationId;

            var validAccess = accessRegistrationId != null &&
                              context.Caller.SecurityLevel == SecurityGroupType.Owner;

            if (!validAccess)
            {
                throw new OdinSecurityException("Invalid call to Delete app client");
            }

            var client = await clientRegistrationStorage.GetAsync<AppClientRegistration>(accessRegistrationId);

            if (null == client)
            {
                throw new OdinClientException("Invalid access reg id", OdinClientErrorCode.InvalidAccessRegistrationId);
            }

            await clientRegistrationStorage.DeleteAsync(accessRegistrationId);
        }

        public async Task DeleteClientAsync(GuidId accessRegistrationId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            var client = await clientRegistrationStorage.GetAsync<AppClientRegistration>(accessRegistrationId);

            if (null == client)
            {
                throw new OdinClientException("Invalid access reg id", OdinClientErrorCode.InvalidAccessRegistrationId);
            }

            await clientRegistrationStorage.DeleteAsync(accessRegistrationId);
        }

        public async Task AllowClientAsync(GuidId accessRegistrationId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            var client = await clientRegistrationStorage.GetAsync<AppClientRegistration>(accessRegistrationId);

            if (null == client)
            {
                throw new OdinClientException("Invalid access reg id", OdinClientErrorCode.InvalidAccessRegistrationId);
            }

            client.ServerHalfOfClientKey.IsRevoked = false;
            await SaveClientAsync(client);
        }

        /// <summary>
        /// Deletes the registration row only -- the last step of <see cref="AppUninstallService.UninstallAsync"/>,
        /// which removes the app's clients, grants, circles and drives first. Off the interface so nothing else can
        /// half-delete an app.
        /// </summary>
        internal async Task DeleteRegistrationAsync(GuidId appId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            var app = await GetAppRegistrationInternalAsync(appId);

            if (null == app)
            {
                throw new OdinClientException("Invalid App Id", OdinClientErrorCode.AppNotRegistered);
            }

            await db.AppRegistrations.DeleteAsync(appId);
            await AppGrantsChangedAsync(appId);
        }

        public Task RemoveCirclesFromAllAppsAsync(IReadOnlyCollection<Guid> circleIds, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            return UpdateAllAppsAsync(appReg => appReg.AuthorizedCircles?.RemoveAll(circleIds.Contains) > 0);
        }

        /// <summary>
        /// Takes a deleted drive out of every app's grants: for the owner console, or the app that owns the drive deleting
        /// it (DriveDeletionService checks which first, #2248).  Bookkeeping; no key is needed.
        /// </summary>
        public Task RemoveDriveFromAllAppsAsync(Guid driveId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertCallerIsOwner();
            return UpdateAllAppsAsync(appReg =>
            {
                var removed = appReg.AppKeyStore?.DriveGrants?.RemoveAll(g => g.DriveId == driveId) > 0;

                var circleDrives = appReg.CircleMemberPermissionGrant?.Drives?.ToList();
                if (circleDrives?.RemoveAll(g => g.PermissionedDrive.Drive.Alias == driveId) > 0)
                {
                    appReg.CircleMemberPermissionGrant!.Drives = circleDrives;
                    removed = true;
                }

                return removed;
            });
        }

        /// <summary>Applies <paramref name="update"/> to every registration, saving each one it changed.  Its callers check who may.</summary>
        private async Task UpdateAllAppsAsync(Func<AppRegistration, bool> update)
        {
            foreach (var appReg in await GetAllAppRegistrationsInternalAsync())
            {
                if (update(appReg))
                {
                    await SaveAsync(appReg);
                }
            }

            await AppGrantsChangedAsync();
        }

        public async Task<List<RedactedAppRegistration>> GetRegisteredAppsAsync(IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            return await GetRegisteredAppsInternalAsync();
        }

        private async Task<List<RedactedAppRegistration>> GetRegisteredAppsInternalAsync()
        {
            return (await GetAllAppRegistrationsInternalAsync()).Select(app => app.Redacted()).ToList();
        }

        private async Task<List<AppRegistration>> GetAllAppRegistrationsInternalAsync()
        {
            var apps = (await db.AppRegistrations.GetAllAsync()).Select(FromRecord).ToList();

            // Pre-v13 the registrations are still blob rows -- see LegacyDefinitionStore.  A union
            // rather than a replacement: an app registered during the window is already in the table,
            // and it is the newer of the two.  The move skips ids the table already holds, so the pair
            // resolves the same way afterwards.
            if (await legacyStore.IsPreMoveAsync())
            {
                var known = apps.Select(a => (Guid)a.AppId).ToHashSet();
                apps.AddRange((await legacyStore.ReadAppRegistrationsAsync())
                    .Where(a => !known.Contains((Guid)a.AppId)));
            }

            return apps;
        }

        private async Task SaveClientAsync(AppClientRegistration appClientRegistration)
        {
            await clientRegistrationStorage.SaveAsync(appClientRegistration);
        }

        private async Task<AppRegistration?> GetAppRegistrationInternalAsync(GuidId appId)
        {
            var record = await db.AppRegistrations.GetAsync(appId);
            if (record != null)
            {
                return FromRecord(record);
            }

            // Pre-v13 only.  After the move a missing row means the app was deleted, and the blob copy
            // it left behind must not answer for it -- LegacyDefinitionStore says why the gate is the
            // version and not the miss.
            if (!await legacyStore.IsPreMoveAsync())
            {
                return null;
            }

            return (await legacyStore.ReadAppRegistrationsAsync())
                .SingleOrDefault(a => (Guid)a.AppId == (Guid)appId);
        }

        private async Task NotifyAppChanged(AppRegistration? oldAppRegistration, AppRegistration newAppRegistration,
            IOdinContext odinContext)
        {
            await mediator.Publish(new AppRegistrationChangedNotification
            {
                OldAppRegistration = oldAppRegistration,
                NewAppRegistration = newAppRegistration,
                OdinContext = odinContext,
            });
        }

        /// <summary>
        /// The slug the app will hold: the one it asked for.
        /// </summary>
        /// <remarks>
        /// Required.  A slug is the app half of <c>/apps/{appSlug}/drives/{driveSlug}</c>, so an app
        /// without one is unaddressable; deriving one from the display name produced addresses nobody
        /// chose ("Homebase - Location" became <c>homebase-locat</c>), which is why a missing slug is now
        /// refused instead.  No exceptions: a built-in sends the slug its tree definition names.
        /// <para>
        /// A requested slug is taken as given (lowercased, as every <see cref="OdinSlug"/> is) or refused
        /// -- never quietly replaced with a derived one.
        /// It is an address other identities resolve against, so handing back a different one would be
        /// worse than saying no.  Registration is first-come, and
        /// <c>UNIQUE(identityId, AppSlug)</c> would refuse it at the database anyway; this only makes the
        /// refusal a clear client error rather than a constraint violation.
        /// </para>
        /// </remarks>
        private async Task<OdinSlug> AssignSlugAsync(Guid appId, OdinSlug requested)
        {
            // Required for every app, built-ins included (#1901): missing or malformed is a client error.
            // A built-in's slug is defined in the tree (AppDefinition.AppSlug) and
            // Provisioner sends it like any other caller.
            var requestedSlug = OdinSlug.Required(requested, nameof(AppRegistrationRequest.AppSlug));

            // The tree's slugs belong to the apps it names, registered or not: "chat" resolving to
            // whoever asked for it first would put another app at the address every client already
            // builds.
            if (Reserved.AppSlugReservedForAnother(requestedSlug, appId) is { } reservedBy)
            {
                throw new OdinClientException(
                    $"The app slug '{requestedSlug}' is reserved for {reservedBy.Name} ({reservedBy.AppId}).",
                    OdinClientErrorCode.IdAlreadyExists);
            }

            // One indexed lookup: UNIQUE(identityId, AppSlug) is what this refuses ahead of, and
            // GetByAppSlugAsync is served by that same index.
            var holder = await db.AppRegistrations.GetByAppSlugAsync(requestedSlug);
            var alreadyTaken = holder != null && holder.AppId != appId;

            // Pre-v13 the table holds only what was registered during the window, so it is not the whole
            // picture: a slug free here could still be one the move is about to coin for a blob app, and
            // the move would then fail on UNIQUE(identityId, AppSlug). The legacy slugs are resolved by
            // the same generator the move uses, so refusing them here is refusing exactly what it
            // will want.
            if (!alreadyTaken && await legacyStore.IsPreMoveAsync())
            {
                alreadyTaken = (await legacyStore.ReadAppRegistrationsAsync()).Any(reg =>
                    (Guid)reg.AppId != (Guid)appId &&
                    requestedSlug == reg.AppSlug);
            }

            if (alreadyTaken)
            {
                throw new OdinClientException(
                    $"The app slug '{requestedSlug}' is already registered on this identity.",
                    OdinClientErrorCode.IdAlreadyExists);
            }

            return requestedSlug;
        }

        /// <summary>
        /// Writes a registration to its row.  AppId, AppSlug, Name and CorsHostName are columns; the rest
        /// of the registration rides <c>grantJson</c>.
        /// </summary>
        /// <summary>
        /// Gives an app the slug the tree names, if it has a different one.  Migration only.
        /// </summary>
        /// <remarks>
        /// A slug is immutable through every normal path -- an update carries the stored value forward,
        /// precisely because other identities resolve against it.  This exists because the tree is the
        /// source of truth for the apps it declares, and a registration created before that derived its
        /// slug from the display name instead: "Homebase - Location" became <c>homebase-locat</c>.
        /// </remarks>
        public async Task<bool> ApplyTreeSlugAsync(Guid appId, OdinSlug appSlug, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            var record = await db.AppRegistrations.GetAsync(appId);
            if (record == null || record.AppSlug == appSlug)
            {
                return false;
            }

            var taken = (await db.AppRegistrations.GetAllAsync())
                .Any(r => r.AppId != appId && r.AppSlug == appSlug);

            if (taken)
            {
                throw new OdinSystemException(
                    $"Cannot give app {appId} the slug '{appSlug}': another app already holds it");
            }

            record.AppSlug = appSlug;
            await db.AppRegistrations.UpsertAsync(record);
            return true;
        }

        /// <summary>Saves a change to a registered app; a new one is inserted by <see cref="RegisterAppAsync"/>.</summary>
        private async Task SaveAsync(AppRegistration appReg)
        {
            await AssertKeepsKeysAsync(appReg);

            // A drive-key copy lives as long as the grant that reads with it: a grant removed or narrowed to writing,
            // or a drive deleted, takes it, so a grant given again gets a fresh one from the backfill
            if (appReg.ZkAppKeyEncryptedStorageKeys is { Count: > 0 } copies)
            {
                var keyed = KeyedDriveIds(appReg).ToHashSet();
                foreach (var driveId in copies.Keys.Where(d => !keyed.Contains(d)).ToList())
                {
                    copies.Remove(driveId);
                }
            }

            // Its copy of the signing key lives as long as its permission to sign: taking the permission off takes the
            // copy in the same write, so a permission given again gets a fresh one from the owner's browser
            if (!appReg.MaySignDocuments())
            {
                appReg.ZkAppKeyEncryptedSigningPrivateKey = null;
            }

            // An update, so an app uninstalled since it was read isn't written back.  Before v13 an app may live only
            // in the legacy store, and its first change moves it into the table.
            var record = ToRecord(appReg);
            if (await db.AppRegistrations.UpdateAsync(record) == 0 &&
                !(await legacyStore.IsPreMoveAsync() && await db.AppRegistrations.TryInsertAsync(record)))
            {
                throw new OdinSystemException($"App {appReg.AppId} was uninstalled while it was being changed");
            }
        }

        /// <summary>
        /// Under every change to an app (#2039): its keys are never replaced.  Its devices hold its key store key, and its
        /// zero-knowledge key locks their copies of drive keys, so a new one would cut them off.  Starting over with new
        /// keys is uninstalling the app and installing it again.
        /// </summary>
        private async Task AssertKeepsKeysAsync(AppRegistration appReg)
        {
            var stored = await GetAppRegistrationInternalAsync(appReg.AppId)
                         ?? throw new OdinSystemException($"App {appReg.AppId} isn't registered; a change never registers it");

            if (!SymmetricKeyEncryptedAes.AreSame(stored.AppKeyStore?.MasterKeyEncryptedKeyStoreKey,
                    appReg.AppKeyStore?.MasterKeyEncryptedKeyStoreKey))
            {
                throw new OdinSystemException($"A change to app {appReg.AppId} would replace its key store key");
            }

            if (stored.ZkMasterKeyEncryptedAppKey != null && stored.ZkMasterKeyEncryptedAppKey != appReg.ZkMasterKeyEncryptedAppKey)
            {
                throw new OdinSystemException($"A change to app {appReg.AppId} would replace its zero-knowledge key");
            }
        }

        private static OdinClientException AlreadyRegistered(Guid appId) =>
            new($"App {appId} is already registered", OdinClientErrorCode.AppAlreadyRegistered);

        internal static AppRegistrationsRecord ToRecord(AppRegistration appReg)
        {
            if (!appReg.AppSlug.HasValue)
            {
                throw new OdinSystemException(
                    $"App {appReg.AppId} has no valid slug ('{appReg.AppSlug}'); it cannot be persisted");
            }

            return new AppRegistrationsRecord
            {
                AppId = appReg.AppId,
                AppSlug = appReg.AppSlug,
                Name = appReg.Name,
                CorsHostName = appReg.CorsHostName,
                grantJson = OdinSystemSerializer.Serialize(appReg),
                detailsJson = null
            };
        }

        internal static AppRegistration FromRecord(AppRegistrationsRecord record)
        {
            var appReg = OdinSystemSerializer.Deserialize<AppRegistration>(record.grantJson)
                         ?? throw new OdinSystemException($"App registration {record.AppId} has unreadable grantJson");

            appReg.AppId = record.AppId;
            appReg.AppSlug = new OdinSlug(record.AppSlug);
            appReg.Name = record.Name;
            appReg.CorsHostName = record.CorsHostName;

            return appReg;
        }

        /// <summary>Drops the cached app contexts and tells the sockets carrying <paramref name="appId"/> (null: any app)</summary>
        internal async Task AppGrantsChangedAsync(Guid? appId = null)
        {
            await cache.ResetAsync();

            // In a transaction (a reinstall restoring Chat's grants, a browser-made drive's app): a context rebuilt
            // before the commit would be cached with the old grants, so again once it's committed
            if (scopedConnectionFactory.HasTransaction)
            {
                scopedConnectionFactory.AddPostCommitAction(cache.ResetAsync);
            }

            // The sockets carrying the app read its grants again, only once they are committed
            await scopedConnectionFactory.AfterCommitAsync(() =>
                mediator.Publish(new AppGrantsMayHaveChangedNotification { AppId = appId }), logFailure: true);
        }

        /// <summary>
        /// The drives an app is granted and the ICR key it holds: an app that may use transit gets the ICR key and
        /// read-write on the transient temp drive, which it sends files directly over transit with.
        /// </summary>
        private async Task<(List<DriveGrantRequest> Drives, SensitiveByteArray? IcrKey)> GrantInputsAsync(PermissionSet? permissionSet,
            IEnumerable<DriveGrantRequest>? requested, IOdinContext odinContext)
        {
            var drives = new List<DriveGrantRequest>(requested ?? []);
            if (!HasRequestedTransit(permissionSet))
            {
                return (drives, null);
            }

            if (drives.All(d => d.PermissionedDrive.Drive != SystemDriveConstants.TransientTempDrive))
            {
                drives.Add(new DriveGrantRequest
                {
                    PermissionedDrive = new()
                    {
                        Drive = SystemDriveConstants.TransientTempDrive,
                        Permission = DrivePermission.ReadWrite
                    }
                });
            }

            return (drives, await icrKeyService.GetDecryptedIcrKeyAsync(odinContext));
        }

        private bool HasRequestedTransit(PermissionSet? permissionSet)
        {
            if (null == permissionSet)
            {
                return false;
            }

            return permissionSet.HasKey(PermissionKeys.UseTransitRead) ||
                   permissionSet.HasKey(PermissionKeys.UseTransitWrite);
        }
    }
}