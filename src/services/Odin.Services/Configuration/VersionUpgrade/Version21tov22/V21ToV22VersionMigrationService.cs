using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Services.Apps;
using Odin.Services.Apps.Builtin;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;

namespace Odin.Services.Configuration.VersionUpgrade.Version21tov22
{
    /// <summary>
    /// v21 → v22, in seven phases, each its own transaction, the first six checked by <see cref="ValidateUpgradeAsync"/>:
    /// <list type="number">
    /// <item>every WebDrop drive stores <c>BlockEnumeration = true</c> (#2136);</item>
    /// <item>a Filesync or Photos drive the owner made by installing the app is brought to its built-in definition, and
    /// the app and its circle to their declared grants on it (#2136);</item>
    /// <item>the Feed and Mail apps hold only Read on the <see cref="WellKnownAppDrives.ContactDrive"/> (#1614);</item>
    /// <item>the Feed circle gets keyed Read on every Feed channel drive it has no grant on (#1956);</item>
    /// <item>the CDN may read every public channel drive (#1681);</item>
    /// <item>the Lists drive is Chat's, with Chat's declared grants on it (the Lists app never shipped);</item>
    /// <item>Chat gets its grants on the Contacts drive, Public Posts, WebDrop, Vault, Email, Filesync and Photos and its
    /// feed keys, and the Photos circle's members react and comment.</item>
    /// </list>
    /// An app the owner uninstalled (#2138) has no drive, circle or registration left, and each phase works from what the
    /// identity holds, never from what the tree declares, so it finds nothing of that app to change.
    /// </summary>
    public class V21ToV22VersionMigrationService(
        ILogger<V21ToV22VersionMigrationService> logger,
        DriveManager driveManager,
        BuiltinProvisioner builtinProvisioner,
        UninstalledApps uninstalledApps,
        AppRegistrationService appRegistrationService,
        FeedCircleChannelReadGrants channelReadGrants,
        DrivePurgeRegistry drivePurges,
        CircleDefinitionService circleDefinitionService,
        CircleNetworkService circleNetworkService)
    {
        //
        // 1. WebDrop BlockEnumeration (#2136)
        //

        /// <summary>
        /// A WebDrop drive made before the option existed already blocks enumeration: a system drive has what its built-in
        /// definition says (<see cref="StorageDrive.BlockEnumeration"/>).  But its stored value is still off, so anything
        /// that reads the stored details directly -- a report, a backup, an export -- sees a drive anyone may list.  Every
        /// drive of WebDrop's type, the system one included, now stores it, as the issue asks.  For the system drive that
        /// only records what it does; an owner-made drive of the type stops being listable by anyone but the owner, its apps
        /// and the server.  Except one that allows subscriptions, which can't block enumeration
        /// (<c>DriveManager.AssertListingFits</c>): storing it would throw and fail the upgrade on every attempt, so that
        /// drive is left as it is and logged.
        /// </summary>
        public async Task StoreWebDropBlockEnumerationAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();

            foreach (var drive in await WebDropDrivesStoredListableAsync(odinContext))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (drive.AllowSubscriptions)
                {
                    logger.LogWarning("Leaving the WebDrop drive {driveId} listable: it allows subscriptions", drive.Id);
                    continue;
                }

                logger.LogInformation("Storing BlockEnumeration on the WebDrop drive {driveId}", drive.Id);
                await driveManager.StoreBlockEnumerationAsync(drive.Id, true, odinContext);
            }
        }

        private async Task<List<StorageDrive>> WebDropDrivesStoredListableAsync(IOdinContext odinContext)
        {
            var drives = await driveManager.GetDrivesAsync(WellKnownAppDrives.WebDropDrive.Type, PageOptions.All, odinContext);
            return drives.Results.Where(d => !d.Data.BlockEnumeration).ToList();
        }

        //
        // 2. Installed Filesync and Photos (#2136)
        //

        /// <summary>
        /// Filesync and Photos are system drives now, so an owner can no longer change one's settings or archive state.  One
        /// the owner made by installing the app, before, keeps whatever it was given -- archived, say, for good.  It is
        /// unarchived and given its definition's settings, as a new identity's drive has them (decided on #2136), and the
        /// app and its circles get the grants on it the tree declares
        /// (<see cref="BuiltinProvisioner.ReconcileInstalledGrantsAsync"/>).  An app the owner uninstalled is skipped.
        /// </summary>
        public async Task AdoptInstalledFilesyncAndPhotosAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();

            foreach (var drive in await InstalledDrivesNotAsDefinedAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                logger.LogInformation("Resetting the drive {driveId} to its built-in definition", drive.Id);
                await driveManager.ResetToBuiltinDefinitionAsync(drive.Id, odinContext);
            }

            // And the app's and its circles' grants on it, which the install may have made otherwise
            var uninstalled = await uninstalledApps.GetAsync();
            foreach (var (appId, _) in FilesyncAndPhotos.Where(a => !uninstalled.Contains(a.AppId)))
            {
                await builtinProvisioner.ReconcileInstalledGrantsAsync(appId, odinContext);
            }
        }

        private static readonly (Guid AppId, TargetDrive Drive)[] FilesyncAndPhotos =
        [
            (SystemAppConstants.FilesyncAppId, WellKnownAppDrives.FilesyncDrive),
            (SystemAppConstants.PhotobaseAppId, WellKnownAppDrives.PhotobaseDrive)
        ];

        // The Filesync and Photos drives this identity has that differ from their built-in definition: the owner's
        // browser makes them as defined on a new identity, so before this version only an install made one.  None of an
        // app the owner uninstalled, whose drive went with it.
        private async Task<List<StorageDrive>> InstalledDrivesNotAsDefinedAsync()
        {
            var installed = new List<StorageDrive>();
            foreach (var (_, target) in FilesyncAndPhotos)
            {
                var drive = await DriveAtAsync(target);
                if (drive != null &&
                    !BuiltinDrives.MatchesDefinition(drive, BuiltinDrives.DefinitionOf(target)))
                {
                    installed.Add(drive);
                }
            }

            return installed;
        }

        //
        // 3. ContactDrive Read only (#1614)
        //

        // Mail's id is a frozen copy: the old Mail app is being retired, as the old Photo app was, and an
        // older identity may still hold its registration, or have none.  Only registrations the identity holds are read.
        private static readonly Guid MailAppId = Guid.Parse("6e8ecfff-7c15-40e4-94f4-d6e83bfb5857");

        private static readonly Guid[] ReadOnlyContactApps = [SystemAppConstants.FeedAppId, MailAppId];

        // ReadWrite carries React and Comment too, and a comment is a write; Read is all a contact needs.
        private const DrivePermission ContactWrites = DrivePermission.Write | DrivePermission.WriteReactionsAndComments;

        /// <summary>
        /// A direct upload or patch of a contact file replaces its content whole and drops the per-app data
        /// <see cref="Odin.Services.Contacts.ContactService"/> keeps.  Feed and Mail write contacts through that service,
        /// which asserts <see cref="PermissionKeys.ManageContacts"/> and adds Write itself, so they need only Read --
        /// the Read grant carries the drive's storage key.  A new identity is registered that way
        /// (<see cref="SystemAppConstants"/>); registration runs only when the app is absent, so a stored grant is
        /// rewritten here.  Chat is the exception, decided for it alone: it holds Read and Write on the drive, keeps
        /// whatever it holds there, and phase 7 adds what it lacks.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Permission keys are not touched.  Feed in particular keeps what it has: v8 → v9 gave it
        /// <see cref="PermissionKeys.ManageContacts"/> because it held ContactDrive Write, while an identity made
        /// since got the Write without the key.  The key also lets an app block, disconnect and accept connections,
        /// so whether Feed should hold it is a decision of its own.
        /// </para>
        /// <para>
        /// Every other grant and key is kept as it is.  A revoked app is rewritten too, so it is right if the owner
        /// allows it again, and revoked again after: rebuilding its grant clears the flag.  An uninstalled Mail has no
        /// registration, so there is nothing of it to rewrite.
        /// </para>
        /// </remarks>
        public async Task LockContactDriveToReadAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();

            foreach (var app in await ContactAppsAsync(odinContext))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!WritesContactDrive(app))
                {
                    continue;
                }

                logger.LogInformation("Locking app {appName} ({appId}) to Read on the ContactDrive", app.Name, app.AppId);

                var drives = app.Grant.DriveGrants
                    .Select(g => new DriveGrantRequest { PermissionedDrive = WithoutContactWrites(g.PermissionedDrive) })
                    .ToList();

                await appRegistrationService.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
                {
                    AppId = app.AppId,
                    PermissionSet = new PermissionSet(app.Grant.PermissionSet?.Keys ?? []),
                    Drives = drives
                }, odinContext);

                // The rebuilt grant is not revoked; an app the owner revoked stays revoked, and is right when allowed again.
                if (app.IsRevoked)
                {
                    await appRegistrationService.RevokeAppAsync(app.AppId, odinContext);
                }
            }
        }

        private async Task<IEnumerable<RedactedAppRegistration>> ContactAppsAsync(IOdinContext odinContext)
        {
            var apps = await appRegistrationService.GetRegisteredAppsAsync(odinContext);
            return apps.Where(a => ReadOnlyContactApps.Contains(a.AppId));
        }

        private static bool WritesContactDrive(RedactedAppRegistration app) =>
            app.Grant.DriveGrants.Any(g =>
                g.PermissionedDrive.Drive == WellKnownAppDrives.ContactDrive &&
                (g.PermissionedDrive.Permission & ContactWrites) != 0);

        /// <summary>
        /// A ContactDrive grant that writes becomes Read, everything else on it kept; any other grant as it is.  Read is
        /// added, not just kept: it carries the storage key ContactService needs, so a Write-only grant can still
        /// write contacts through it.
        /// </summary>
        private static PermissionedDrive WithoutContactWrites(PermissionedDrive grant)
        {
            if (grant.Drive != WellKnownAppDrives.ContactDrive || (grant.Permission & ContactWrites) == 0)
            {
                return grant;
            }

            var readOnly = grant.Clone();
            readOnly.Permission = (readOnly.Permission & ~ContactWrites) | DrivePermission.Read;
            return readOnly;
        }

        //
        // 4. Feed circle Read on channel drives (#1956)
        //

        /// <summary>
        /// The Feed circle gets Read, with the storage key, on every channel drive the Feed app owns, so a custom or
        /// collaborative channel's encrypted posts reach its members again (<see cref="FeedCircleChannelReadGrants"/>).  A
        /// channel drive made from now on is granted when it is created; this covers the ones made before that the Feed
        /// circle has no grant on.  The grant is added to the circle as the owner has it, not reset to the built-in
        /// definition, and every member is re-minted.
        /// </summary>
        public Task GrantFeedCircleReadOnChannelDrivesAsync(IOdinContext odinContext, CancellationToken cancellationToken) =>
            channelReadGrants.GrantReadOnAllChannelDrivesAsync(odinContext, cancellationToken);

        //
        // 5. CDN on public channel drives (#1681)
        //

        /// <summary>
        /// <c>AllowCdn</c> is opt-in per drive, and only Public Posts is seeded with it.  A channel drive made before the
        /// flag existed, or since without it, is left out of the CDN's grants (<c>CdnAuthPathHandler</c>), though a
        /// channel's content is what the CDN is for.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Only channel drives that allow anonymous reads, which is what Public Posts, seeded CDN-on, already is.  The CDN
        /// reads as <c>System</c> and so passes every file's ACL (docs/file-access.md): on these drives it reaches what it
        /// reaches on Public Posts today, a file with a narrower ACL included.  A connections-only channel and a
        /// zero-knowledge drive are left off.
        /// </para>
        /// <para>
        /// <c>AllowCdn</c> can't tell "never set" from "turned off", so a public channel the owner had turned the CDN off on
        /// is turned back on.  Idempotent; an opt-out after the upgrade is not undone.
        /// </para>
        /// </remarks>
        public async Task EnableCdnOnPublicChannelDrivesAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();

            foreach (var drive in await PublicChannelDrivesWithoutCdnAsync(odinContext))
            {
                cancellationToken.ThrowIfCancellationRequested();
                logger.LogInformation("Turning the CDN on for the public channel drive {driveId}", drive.Id);
                await driveManager.SetDriveAllowCdnAsync(drive.Id, true, odinContext);
            }
        }

        private async Task<List<StorageDrive>> PublicChannelDrivesWithoutCdnAsync(IOdinContext odinContext)
        {
            var channels = await driveManager.GetDrivesAsync(SystemDriveConstants.ChannelDriveType, PageOptions.All, odinContext);
            // Never a zero-knowledge drive: one may still carry anonymous reads from before the settings were checked
            // (2026-11-05), but the CDN setter refuses it, which would hold the identity at v21, and the CDN never reads one
            return channels.Results.Where(d => d.AllowAnonymousReads && !d.IsZeroKnowledge && !d.IsCdnEnabled()).ToList();
        }

        //
        // 6. The Lists drive is Chat's (the Lists app never shipped)
        //

        private static readonly CreateDriveRequest ListsDrive = BuiltinDrives.ListsDrive;

        // A frozen copy: the Lists app's id is gone from the app lists
        private static readonly Guid ListsAppId = Guid.Parse("101c2134-c074-48b9-871b-944bb63548f7");

        /// <summary>
        /// The Lists drive was made for a Lists app that never shipped; Chat is the app that uses it, and owns it from v22.
        /// An identity holds it under the Lists app (made since v14) or the owner console (made before, and never
        /// stamped); either way it is moved to Chat at Chat's address for it, <c>/apps/chat/drives/lists</c>, as a new
        /// identity is given it.  Chat's registration then gets the grants on it it declares and holds none of: a Lists
        /// uninstall would have taken them, and the system-drives pass makes the drive again.  Idempotent.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The drive's old address, under the Lists app, stops resolving.  Chat reaches it by its alias and type.  A Lists
        /// circle, which nothing ever made, is left alone if there is one.
        /// </para>
        /// <para>
        /// If Chat already holds another drive at the slug <c>lists</c>, the move would break the slug's uniqueness, so the
        /// drive is left where it is and logged rather than failing the upgrade on every attempt.
        /// </para>
        /// </remarks>
        public async Task GiveListsDriveToChatAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();

            // An owner who uninstalled the Lists app before v22 has it on their uninstalled list; the app is gone, and its
            // drive is Chat's, which the mark would otherwise keep from being made again
            await uninstalledApps.RemoveAsync(ListsAppId);

            // A Lists uninstall deleted the drive: the system-drives pass ran before the phases, but a purge that ended since
            // left it for this one, which makes it for Chat
            await builtinProvisioner.EnsureDrivesAsync(odinContext);

            var drive = await DriveAtAsync(ListsDrive.TargetDrive);
            if (drive == null)
            {
                // Its delete still being purged: the upgrade waits for it rather than recording v22 without the drive and
                // Chat's grants on it
                if (await drivePurges.GetAsync(ListsDrive.TargetDrive.Alias) is { Kind: DrivePurgeKind.Delete } purge)
                {
                    throw new OdinSystemException("The deleted Lists drive is still being purged; the upgrade gives it to " +
                                                  $"Chat once that is done.  Its last error: {purge.LastError ?? "none"}");
                }

                return;
            }

            if (await MayMoveListsDriveToChatAsync(drive, odinContext))
            {
                logger.LogInformation("Giving the Lists drive {driveId} to Chat; it was app {appId}'s", drive.Id, drive.AppId);
                await driveManager.ApplyAddressAsync(drive.Id, SystemAppConstants.ChatAppId, ListsDrive.DriveSlug,
                    ListsDrive.DriveTypeSlug, odinContext);
            }
            else if (drive.AppId != SystemAppConstants.ChatAppId)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await builtinProvisioner.RestoreDeclaredGrantsAsync(SystemAppConstants.ChatAppId, [ListsDrive.TargetDrive], odinContext);
        }

        /// <summary>True when the Lists drive isn't Chat's and Chat's slug for it is free.</summary>
        private async Task<bool> MayMoveListsDriveToChatAsync(StorageDrive drive, IOdinContext odinContext)
        {
            if (drive.AppId == SystemAppConstants.ChatAppId)
            {
                return false;
            }

            var atTheSlug = await driveManager.GetDriveBySlugAsync(SystemAppConstants.ChatAppId, ListsDrive.DriveSlug, odinContext);
            if (atTheSlug != null && atTheSlug.Id != drive.Id)
            {
                logger.LogWarning("Leaving the Lists drive {driveId} with app {appId}: Chat already has a drive at its slug",
                    drive.Id, drive.AppId);
                return false;
            }

            return true;
        }

        /// <summary>The drive at this alias, when it is of this type.</summary>
        private async Task<StorageDrive> DriveAtAsync(TargetDrive target) =>
            await driveManager.GetDriveAsync(target.Alias) is { } drive && drive.TargetDriveInfo == target ? drive : null;

        //
        // 7. Chat's new grants and keys; the Photos circle reacts and comments
        //

        // Frozen copies: what this version adds, whatever the app definitions say later
        private const DrivePermission ReadWriteOnly = DrivePermission.Read | DrivePermission.Write;
        private const DrivePermission ReactComment = DrivePermission.React | DrivePermission.Comment;

        private static readonly (TargetDrive Drive, DrivePermission Permission)[] ChatGrantsAdded =
        [
            (WellKnownAppDrives.ContactDrive, ReadWriteOnly),
            (WellKnownAppDrives.PublicPostsChannelDrive, DrivePermission.ReadWrite),
            (WellKnownAppDrives.WebDropDrive, ReadWriteOnly),
            (WellKnownAppDrives.VaultDrive, ReadWriteOnly),
            (WellKnownAppDrives.EmailAppDrive, ReadWriteOnly),
            (WellKnownAppDrives.FilesyncDrive, DrivePermission.ReadWrite),
            (WellKnownAppDrives.PhotobaseDrive, DrivePermission.ReadWrite)
        ];

        private static readonly int[] ChatKeysAdded =
        [
            PermissionKeys.ManageFeed, PermissionKeys.PublishStaticContent, PermissionKeys.ReadWhoIFollow, PermissionKeys.ReadMyFollowers
        ];

        /// <summary>
        /// Chat writes contacts, posts, follows, and works with the owner's Vault, Email, WebDrop, Filesync and Photos; and
        /// the members of the Photos circle react and comment, as Filesync's do.  A new identity is given these by its app
        /// definitions (Chat's Write on the Contacts drive once its definition carries it, #2259); an existing one gets
        /// them here, added to what it holds and never taking anything away.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Chat gets its grants only on the drives this identity has: a drive its browser makes later (Vault, Email,
        /// Filesync, Photos on a newer identity) gives Chat its grant then, and the login's backfill locks Chat's copy of a
        /// zero-knowledge drive's key.  None on a drive whose app the owner uninstalled.  Its grant is rebuilt with the same
        /// key store key, so its devices and its copies of zero-knowledge keys stay as they are; a revoked Chat is revoked
        /// again after.  No other app is re-registered.
        /// </para>
        /// <para>
        /// The Photos circle is found by its id or, made by an install of Photos before it was pre-installed, by its slug;
        /// its grant on the Photos drive, if it has one, gets React and Comment (nothing else: Read the owner took away stays
        /// away), and every member is re-minted.  Nothing
        /// when Photos is uninstalled.  Idempotent.
        /// </para>
        /// </remarks>
        public async Task AddChatAndPhotosCircleGrantsAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            var uninstalled = await uninstalledApps.GetAsync();

            await AddChatGrantsAsync(uninstalled, odinContext);

            cancellationToken.ThrowIfCancellationRequested();

            if (await PhotosCircleMissingReactCommentAsync(uninstalled) is { } circle)
            {
                logger.LogInformation("Letting the Photos circle {circleId} react and comment", circle.Id);
                circle.DriveGrants = (circle.DriveGrants ?? []).Select(g =>
                {
                    if (g.PermissionedDrive.Drive != WellKnownAppDrives.PhotobaseDrive)
                    {
                        return g;
                    }

                    // A copy, with whatever else it holds (a temporal read window, say): the stored circle may be shared
                    var grown = g.PermissionedDrive.Clone();
                    grown.Permission |= ReactComment;
                    return new DriveGrantRequest { PermissionedDrive = grown };
                }).ToList();

                // Persists the definition and re-mints every member's grant
                await circleNetworkService.UpdateCircleDefinitionAsync(circle, odinContext);
            }
        }

        /// <summary>Chat's grants and keys, added to what it holds where it lacks them.  Nothing when Chat isn't registered.</summary>
        private async Task AddChatGrantsAsync(IReadOnlySet<Guid> uninstalled, IOdinContext odinContext)
        {
            var chat = await appRegistrationService.GetAppRegistration(SystemAppConstants.ChatAppId, odinContext);
            if (chat == null)
            {
                return;
            }

            // What it holds, as stored (a temporal read window included), but the transient temp drive, which the grant
            // adds for an app holding transit keys
            var drives = chat.Grant.DriveGrants.Select(g => g.PermissionedDrive)
                .Where(d => d.Drive != SystemDriveConstants.TransientTempDrive).ToList();
            var added = 0;
            foreach (var (target, permission) in ChatGrantsAdded)
            {
                var index = drives.FindIndex(d => d.Drive == target);
                var held = index < 0 ? DrivePermission.None : drives[index].Permission;
                if ((held & permission) == permission || BuiltinProvisioner.IsOwnedByAny(target, uninstalled) ||
                    await DriveAtAsync(target) == null)
                {
                    continue;
                }

                if (index < 0)
                {
                    drives.Add(new PermissionedDrive { Drive = target, Permission = permission });
                }
                else
                {
                    var grown = drives[index].Clone();
                    grown.Permission |= permission;
                    drives[index] = grown;
                }

                added++;
            }

            var keys = ChatKeysAdded.Except(chat.Grant.PermissionSet?.Keys ?? []).ToList();
            if (added == 0 && keys.Count == 0)
            {
                return;
            }

            logger.LogInformation("Adding Chat's grants on {drives} drive(s) and {keys} permission key(s)", added, keys.Count);
            await appRegistrationService.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
            {
                AppId = chat.AppId,
                PermissionSet = new PermissionSet([..chat.Grant.PermissionSet?.Keys ?? [], ..keys]),
                Drives = drives.Select(d => new DriveGrantRequest { PermissionedDrive = d }).ToList()
            }, odinContext);

            // Rebuilding the grant lifts a revocation; the owner's stays
            if (chat.IsRevoked)
            {
                await appRegistrationService.RevokeAppAsync(chat.AppId, odinContext);
            }
        }

        /// <summary>The installed Photos circle when its grant on the Photos drive lacks React or Comment; null otherwise.</summary>
        private async Task<CircleDefinition> PhotosCircleMissingReactCommentAsync(IReadOnlySet<Guid> uninstalled)
        {
            if (uninstalled.Contains(SystemAppConstants.PhotobaseAppId) ||
                await circleDefinitionService.GetDeclaredCircleAsync(BuiltinCircles.PhotobaseCircle) is not { } circle)
            {
                return null;
            }

            return (circle.DriveGrants ?? []).Any(g => g.PermissionedDrive.Drive == WellKnownAppDrives.PhotobaseDrive &&
                                               (g.PermissionedDrive.Permission & ReactComment) != ReactComment)
                ? circle
                : null;
        }

        //
        // Every phase's check
        //

        public async Task ValidateUpgradeAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            cancellationToken.ThrowIfCancellationRequested();

            var listable = (await WebDropDrivesStoredListableAsync(odinContext)).Where(d => !d.AllowSubscriptions).ToList();
            if (listable.Count > 0)
            {
                throw new OdinSystemException(
                    $"WebDrop drive(s) {string.Join(", ", listable.Select(d => d.Id))} still store BlockEnumeration off");
            }

            var unreset = await InstalledDrivesNotAsDefinedAsync();
            if (unreset.Count > 0)
            {
                throw new OdinSystemException(
                    $"Drive(s) {string.Join(", ", unreset.Select(d => d.Id))} don't match their built-in definition");
            }

            foreach (var app in await ContactAppsAsync(odinContext))
            {
                if (WritesContactDrive(app))
                {
                    throw new OdinSystemException($"App {app.Name} ({app.AppId}) holds more than Read on the ContactDrive");
                }
            }

            var ungranted = await channelReadGrants.UngrantedChannelDrivesAsync(odinContext);
            if (ungranted.Count > 0)
            {
                throw new OdinSystemException(
                    $"The Feed circle has no grant on channel drive(s) {string.Join(", ", ungranted.Select(d => d.Alias))}");
            }

            var withoutCdn = await PublicChannelDrivesWithoutCdnAsync(odinContext);
            if (withoutCdn.Count != 0)
            {
                throw new OdinSystemException(
                    $"Public channel drive(s) {string.Join(", ", withoutCdn.Select(d => d.Id))} still have the CDN off");
            }

            if (await DriveAtAsync(ListsDrive.TargetDrive) is { } lists && await MayMoveListsDriveToChatAsync(lists, odinContext))
            {
                throw new OdinSystemException($"The Lists drive {lists.Id} is still app {lists.AppId}'s, not Chat's");
            }

            // Phase 7 isn't checked: it only adds, idempotently, and an identity made at v22 gets what it adds from the app
            // definitions rather than from the phase
        }
    }
}
