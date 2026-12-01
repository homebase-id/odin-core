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

namespace Odin.Services.Configuration.VersionUpgrade.Version21tov22
{
    /// <summary>
    /// v21 → v22, in five phases, each its own transaction and each checked by <see cref="ValidateUpgradeAsync"/>:
    /// <list type="number">
    /// <item>every WebDrop drive stores <c>BlockEnumeration = true</c> (#2136);</item>
    /// <item>a Filesync or Photos drive the owner made by installing the app is brought to its built-in definition, and
    /// the app and its circle to their declared grants on it (#2136);</item>
    /// <item>the Chat, Feed and Mail apps hold only Read on the <see cref="WellKnownAppDrives.ContactDrive"/> (#1614);</item>
    /// <item>the Feed circle gets keyed Read on every Feed channel drive it has no grant on (#1956);</item>
    /// <item>the CDN may read every public channel drive (#1681).</item>
    /// </list>
    /// An app the owner uninstalled (#2138) has no drive, circle or registration left, and each phase works from what the
    /// identity holds, never from what the tree declares, so it finds nothing of that app to change.
    /// </summary>
    public class V21ToV22VersionMigrationService(
        ILogger<V21ToV22VersionMigrationService> logger,
        DriveManager driveManager,
        BuiltinProvisioner builtinProvisioner,
        UninstalledBuiltinApps uninstalledApps,
        AppRegistrationService appRegistrationService,
        FeedCircleChannelReadGrants channelReadGrants)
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

            foreach (var (drive, _) in await InstalledDrivesAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                logger.LogInformation("Resetting the drive {driveId} to its built-in definition", drive.Id);
                await driveManager.ResetToBuiltinDefinitionAsync(drive.Id, odinContext);
            }

            // And the app's and its circles' grants on it, which the install may have made otherwise
            foreach (var appId in FilesyncAndPhotos)
            {
                if (!await uninstalledApps.ContainsAsync(appId))
                {
                    await builtinProvisioner.ReconcileInstalledGrantsAsync(appId, odinContext);
                }
            }
        }

        private static readonly Guid[] FilesyncAndPhotos = [SystemAppConstants.FilesyncAppId, SystemAppConstants.PhotobaseAppId];

        // The Filesync and Photos drives this identity has: the owner's browser makes them on a new identity, so before
        // this version only an install did.  None of an app the owner uninstalled, whose drive went with it.
        private async Task<List<(StorageDrive Drive, CreateDriveRequest Definition)>> InstalledDrivesAsync()
        {
            var installed = new List<(StorageDrive, CreateDriveRequest)>();
            foreach (var target in new[] { WellKnownAppDrives.FilesyncDrive, WellKnownAppDrives.PhotobaseDrive })
            {
                var drive = await driveManager.GetDriveAsync(target.Alias);
                if (drive != null && drive.TargetDriveInfo == target)
                {
                    installed.Add((drive, BuiltinDrives.DefinitionOf(target)));
                }
            }

            return installed;
        }

        //
        // 3. ContactDrive Read only (#1614)
        //

        private static readonly Guid[] ReadOnlyContactApps =
            [SystemAppConstants.ChatAppId, SystemAppConstants.FeedAppId, SystemAppConstants.MailAppId];

        // ReadWrite carries React and Comment too, and a comment is a write; Read is all a contact needs.
        private const DrivePermission ContactWrites = DrivePermission.Write | DrivePermission.WriteReactionsAndComments;

        /// <summary>
        /// A direct upload or patch of a contact file replaces its content whole and drops the per-app data
        /// <see cref="Odin.Services.Contacts.ContactService"/> keeps.  Contact writes go through that service, which
        /// asserts <see cref="PermissionKeys.ManageContacts"/> and adds Write itself, so the apps need only Read --
        /// the Read grant carries the drive's storage key.  A new identity is registered that way
        /// (<see cref="SystemAppConstants"/>); registration runs only when the app is absent, so a stored grant is
        /// rewritten here.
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

            var drives = await PublicChannelDrivesWithoutCdnAsync(odinContext);
            foreach (var drive in drives)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await driveManager.SetDriveAllowCdnAsync(drive.Id, true, odinContext);
                logger.LogDebug("v21->v22: the CDN may now read channel drive {drive}", drive.Name);
            }

            logger.LogInformation("v21->v22: turned the CDN on for {count} public channel drive(s)", drives.Count);
        }

        private async Task<List<StorageDrive>> PublicChannelDrivesWithoutCdnAsync(IOdinContext odinContext)
        {
            var channels = await driveManager.GetDrivesAsync(SystemDriveConstants.ChannelDriveType, PageOptions.All, odinContext);
            // Never a zero-knowledge drive: one may still carry anonymous reads from before the settings were checked
            // (2026-11-05), but the CDN setter refuses it, which would hold the identity at v21, and the CDN never reads one
            return channels.Results.Where(d => d.AllowAnonymousReads && !d.IsZeroKnowledge && !d.IsCdnEnabled()).ToList();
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

            var unreset = (await InstalledDrivesAsync()).Where(d => !BuiltinDrives.MatchesDefinition(d.Drive, d.Definition)).ToList();
            if (unreset.Count > 0)
            {
                throw new OdinSystemException(
                    $"Drive(s) {string.Join(", ", unreset.Select(d => d.Drive.Id))} don't match their built-in definition");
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
                    $"v21->v22 left {withoutCdn.Count} public channel drive(s) without the CDN: " +
                    string.Join(", ", withoutCdn.Select(d => d.Name)));
            }
        }
    }
}
