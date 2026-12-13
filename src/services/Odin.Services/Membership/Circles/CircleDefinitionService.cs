using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MediatR;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Connection;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Storage.Database.Identity.Wrappers;
using Odin.Core.Storage.Exceptions;
using Odin.Core.Time;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Base;
using Odin.Services.Configuration.VersionUpgrade.Version12tov13;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;

namespace Odin.Services.Membership.Circles
{
    /// <summary>
    /// Circle definitions live in the <c>Circle</c> table, one row per circle.
    /// </summary>
    /// <remarks>
    /// They used to live in the shared key-three-value blob, where <c>AppId</c> and <c>GrantOn</c> could
    /// not be queried or constrained at all.  The enrollment pipeline has to ask "which circles enrol on
    /// connect?" on the hot path, which is a <c>WHERE GrantOn = ?</c> against an indexed column, not a
    /// load-all-and-deserialize.  <see cref="CircleDefinitionMigrationService"/> copies existing rows
    /// across.
    /// <para>
    /// Those four fields are columns and are excluded from the row's <c>data</c> blob, so a query on the
    /// column can never disagree with the hydrated object.
    /// </para>
    /// </remarks>
    public class CircleDefinitionService(
        IDriveManager driveManager,
        IdentityDatabase db,
        LegacyDefinitionStore legacyStore,
        OdinContextCache odinContextCache,
        UninstalledApps uninstalledApps,
        IMediator mediator,
        ScopedIdentityConnectionFactory scopedConnectionFactory)
    {

        public async Task<CircleDefinition> CreateAsync(CreateCircleRequest request)
        {
            return await this.CreateCircleInternalAsync(request);
        }

        // The app-owned circles are not created here.  They have one declaration -- the tree -- and one
        // creator, EnsureCircleExistsAsync, which is the only path that carries AppId, GrantOn and
        // Designation onto the row.  Emergency Location Access used to be created here too, from a second
        // copy of its definition that omitted all three, and because this runs before provisioning that
        // unowned row is the one every identity ended up with.

        /// <summary>
        /// Provisions the circles owned by the provisioned apps.  A circle whose app is not provisioned is not
        /// created here -- it arrives with the app.
        /// </summary>
        /// <remarks>
        /// Created with <c>skipValidation</c> for the same reason the circles above are: this runs before
        /// the drives exist (see <c>TenantConfigService.EnsureInitialOwnerSetupAsync</c>, where circles
        /// precede drives), so the drive-exists check would fail on a definition that is perfectly valid
        /// once setup finishes.
        /// </remarks>
        /// <summary>
        /// Creates a circle that ships with an identity, if it is not already there.
        /// </summary>
        /// <remarks>
        /// <c>skipValidation</c> because provisioning creates circles before the drives they grant --
        /// see the ordering in <c>Provisioner</c>. The definition is valid once setup finishes;
        /// it just is not yet when it is written.
        /// </remarks>
        /// <summary>
        /// Makes a circle match what the app tree says it should be.  Migration only.
        /// </summary>
        /// <remarks>
        /// <see cref="UpdateAsync"/> deliberately will not set <c>AppId</c> -- ownership must not be
        /// reassignable by anyone who can PUT a definition.  This is the exception, and it exists because
        /// the tree is the source of truth for the circles it declares.
        /// <para>
        /// It corrects rather than fills: a circle that already carries a different owner is moved to the
        /// one the tree names.  Filling only when empty would leave behind whatever an earlier build
        /// wrote -- the relationship circles were briefly stamped to chat before the mapping put them
        /// under Contacts, and a fill-only stamp would silently keep them there forever.
        /// </para>
        /// </remarks>
        internal async Task<bool> ApplyTreeDefinitionAsync(Guid circleId, Guid appId, CircleGrantOn grantOn,
            CircleDesignation designation)
        {
            var circle = await GetCircleAsync(circleId);
            if (circle == null)
            {
                return false;
            }

            if (circle.AppId == appId && circle.GrantOn == grantOn && circle.Designation == designation)
            {
                return false;
            }

            AssertDesignationMayChange(circle, designation);

            if (circle.AppId != appId)
            {
                await AssertSlugFreeInAppAsync(circle, appId);
            }

            circle.AppId = appId;
            circle.GrantOn = grantOn;
            circle.Designation = designation;

            // The deposit-only rule has to hold whenever GrantOn changes, and this is one such change.
            await AssertGrantRulesAsync(circle);

            await db.CircleCached.UpsertAsync(ToRecord(circle));
            return true;
        }

        /// <summary>
        /// Hands one of the owner's own circles to an app, once.
        /// </summary>
        /// <remarks>
        /// The narrow exception to the rule <see cref="UpdateAsync"/> enforces.  That rule is really two:
        /// ownership must not be settable by anyone who can PUT a definition, and ownership must not
        /// <i>change</i> once set.  Only the first has to give way for an owner to adopt a circle that
        /// belongs to no app -- so this refuses a circle that already has an owner rather than moving it,
        /// and the second rule still holds everywhere.
        /// <para>
        /// <c>PendingEnrollment.OwningAppId</c> denormalises this field, so any change to it strands the
        /// copies unless they move too.  <c>CircleNetworkService.SetCircleOwningAppAsync</c> re-points
        /// them for exactly that reason -- the same loop the app-to-app move uses.  What stays refused
        /// here is taking a circle from another app, which is a different operation with its own
        /// endpoint.
        /// </para>
        /// <para>
        /// Caller checks the caller; this checks the circle.  Permission and app-existence live in
        /// <c>CircleNetworkService.SetCircleOwningAppAsync</c>.
        /// </para>
        /// </remarks>
        internal async Task SetOwningAppAsync(GuidId circleId, Guid appId)
        {
            var circle = await GetCircleAsync(circleId);
            if (circle == null)
            {
                throw new OdinClientException($"Circle {circleId} does not exist",
                    OdinClientErrorCode.CircleNotFound);
            }

            if (!OwnerConsoleApp.IsOwnerConsole(circle.AppId))
            {
                // Deliberately not idempotent even when the app matches: a caller re-sending the same
                // adoption is indistinguishable from one racing another app for the circle, and the
                // second reading is the one worth failing loudly on.
                throw new OdinClientException(
                    $"Circle {circleId} already belongs to app {circle.AppId}; ownership cannot be reassigned",
                    OdinClientErrorCode.CircleAlreadyHasOwningApp);
            }

            await AssertSlugFreeInAppAsync(circle, appId);

            circle.AppId = appId;
            circle.LastUpdated = UnixTimeUtc.Now().milliseconds;

            // GrantOn is untouched, so a circle cannot become ambient by being adopted -- but the
            // invariant is cheap to re-assert and this is a write.
            await AssertGrantRulesAsync(circle);

            await db.CircleCached.UpsertAsync(ToRecord(circle));
        }

        /// <summary>
        /// Moves a circle from one owning app to another.  The escape hatch, not the ordinary path.
        /// </summary>
        /// <remarks>
        /// <see cref="SetOwningAppAsync"/> exists because ownership should not move; this exists
        /// because sometimes it has to, and the alternative is deleting and rebuilding a circle whose
        /// membership the owner would then have to reconstruct by hand.
        /// <para>
        /// It does not touch the denormalised copies in <c>PendingEnrollment.OwningAppId</c>, and it
        /// must not be called without also rewriting them -- an entry left pointing at the previous
        /// app is claimed by nobody: the processing pass filters on that copy, so only the old app
        /// looks at it, and the old app can no longer source the circle's drive keys.  The queue
        /// rewrite lives with the connections in
        /// <c>CircleNetworkService.ReassignCircleOwningAppAsync</c>, which is the only caller.
        /// </para>
        /// </remarks>
        internal async Task ReassignOwningAppAsync(GuidId circleId, Guid appId)
        {
            var circle = await GetCircleAsync(circleId);
            if (circle == null)
            {
                throw new OdinClientException($"Circle {circleId} does not exist",
                    OdinClientErrorCode.CircleNotFound);
            }

            await AssertSlugFreeInAppAsync(circle, appId);

            circle.AppId = appId;
            circle.LastUpdated = UnixTimeUtc.Now().milliseconds;

            await AssertGrantRulesAsync(circle);

            await db.CircleCached.UpsertAsync(ToRecord(circle));
        }

        /// <summary>
        /// Names the owner console as a circle's owner, if nothing owns it yet.  Migration only.
        /// </summary>
        /// <remarks>
        /// Fills, never corrects: a circle that already names an app is left alone, so the v18 -&gt; v19
        /// pass can be repeated without moving anything.
        /// <para>
        /// No <see cref="AssertGrantRulesAsync"/> call, for the same reason
        /// <see cref="ApplyTreeEmojiIfUnsetAsync"/> makes none: that invariant is about <c>GrantOn</c> and
        /// the drives a circle grants, and this changes neither.
        /// </para>
        /// </remarks>
        internal async Task<bool> StampOwnerConsoleIfUnsetAsync(Guid circleId)
        {
            var circle = await GetCircleAsync(circleId);
            if (circle == null || circle.AppId.HasValue)
            {
                return false;
            }

            // Cannot fail for a circle the Circle table migration slugged: it deduplicated ownerless
            // circles together with the owner console's for this move.  Checked anyway, since it is a move.
            await AssertSlugFreeInAppAsync(circle, OwnerConsoleApp.AppId);

            circle.AppId = OwnerConsoleApp.AppId;
            circle.LastUpdated = UnixTimeUtc.Now().milliseconds;

            await db.CircleCached.UpsertAsync(ToRecord(circle));
            return true;
        }

        /// <summary>
        /// Gives a circle the emoji the tree names, but only if it does not have one.  Migration only.
        /// </summary>
        /// <remarks>
        /// Fills rather than corrects, which is the opposite of <see cref="ApplyTreeDefinitionAsync"/> and
        /// deliberately so.  Ownership, enrolment and designation are the tree's to dictate; the emoji is
        /// the owner's -- it is editable through <see cref="UpdateAsync"/>, so a circle that already carries
        /// one carries a choice somebody made, and the tree must not overwrite it.  The tree's value is a
        /// default for circles that never got one, nothing more.
        /// </remarks>
        internal async Task<bool> ApplyTreeEmojiIfUnsetAsync(Guid circleId, string emoji)
        {
            if (string.IsNullOrWhiteSpace(emoji))
            {
                return false;
            }

            var circle = await GetCircleAsync(circleId);
            if (circle == null || !string.IsNullOrWhiteSpace(circle.Emoji))
            {
                return false;
            }

            circle.Emoji = emoji;

            // No AssertGrantRulesAsync here: that invariant is about GrantOn and the drive
            // grants, and this touches neither.
            await db.CircleCached.UpsertAsync(ToRecord(circle));
            return true;
        }

        /// <summary>
        /// A declared circle as this identity holds it: by its id, or by its address within its app, which is how an
        /// install made it under an id of its own -- Filesync's or Photos' from before they were pre-installed (#2136), or one an
        /// app declared at the tree's slug when it was installed (#2138).  A second row at that address can't be stored.
        /// </summary>
        public async Task<CircleDefinition> GetDeclaredCircleAsync(CircleDefinition def) =>
            await GetCircleAsync(def.Id) ??
            (def.AppId is { } appId && def.Slug.HasValue ? await GetCircleByAppSlugAsync(appId, def.Slug) : null);

        /// <summary>Creates a declared circle unless it exists (<see cref="GetDeclaredCircleAsync"/>), which is left as it is.</summary>
        public async Task EnsureCircleExistsAsync(CircleDefinition def)
        {
            if (await GetDeclaredCircleAsync(def) != null)
            {
                return;
            }

            await CreateCircleInternalAsync(new CreateCircleRequest
            {
                Id = def.Id,
                Name = def.Name,
                Slug = def.Slug,
                Description = def.Description,
                DriveGrants = def.DriveGrants,
                Permissions = def.Permissions,
                AppId = def.AppId,
                GrantOn = def.GrantOn,
                Designation = def.Designation,
                Emoji = def.Emoji
            }, skipValidation: true);

            // Its app's grants list the circles it owns; nothing else tells of this one
            if (def.AppId is { } appId && !OwnerConsoleApp.IsOwnerConsole(appId))
            {
                await scopedConnectionFactory.AfterCommitAsync(() =>
                    mediator.Publish(new AppGrantsMayHaveChangedNotification { AppId = appId }), logFailure: true);
            }
        }

        public async Task UpdateAsync(CircleDefinition newCircleDefinition, bool skipValidation = false)
        {
            var existingCircle = await GetCircleAsync(newCircleDefinition.Id);

            if (!skipValidation)
            {
                // An app's circle that granted nothing, as an install may declare it, may stay so (renamed, say); the
                // owner's own circles keep the rule
                var appsCircleGrantingNothing = existingCircle is { AppId: { } owningApp } && !OwnerConsoleApp.IsOwnerConsole(owningApp) &&
                                                GrantsNothing(existingCircle);
                await AssertValidAsync(newCircleDefinition.Designation, newCircleDefinition.Permissions,
                    newCircleDefinition.DriveGrants?.ToList(), mayGrantNothing: appsCircleGrantingNothing);
            }

            if (null == existingCircle)
            {
                throw new OdinClientException($"Invalid circle {newCircleDefinition.Id}", OdinClientErrorCode.UnknownId);
            }

            existingCircle.LastUpdated = UnixTimeUtc.Now().milliseconds;
            existingCircle.Description = newCircleDefinition.Description;
            existingCircle.Name = newCircleDefinition.Name;
            existingCircle.DriveGrants = newCircleDefinition.DriveGrants;
            existingCircle.Permissions = newCircleDefinition.Permissions;

            // AppId deliberately not taken from the request: ownership is set when the circle is
            // created and must not be reassignable by anyone who can PUT a definition.  Nor is Slug: it
            // is the circle's address within its app, and immutable once written (#1939).
            existingCircle.GrantOn = newCircleDefinition.GrantOn;
            AssertDesignationMayChange(existingCircle, newCircleDefinition.Designation);
            existingCircle.Designation = newCircleDefinition.Designation;
            existingCircle.Emoji = newCircleDefinition.Emoji;

            // Disabled deliberately not taken from the request either: it keeps the stored value, and
            // only SetDisabledAsync changes it.  A PUT built without the field would otherwise quietly
            // re-enable a disabled circle, and without the Disabled/Enabled notification.

            // Re-checked on every write, not just the first: the invariant has to hold whenever GrantOn
            // changes, and an update is the way a circle becomes ambient.
            await AssertGrantRulesAsync(existingCircle);

            await db.CircleCached.UpsertAsync(ToRecord(existingCircle));
        }

        /// <summary>
        /// The only writer of <see cref="CircleDefinition.Disabled"/>; <see cref="UpdateAsync"/> keeps
        /// the stored value.  Resets the cached peer contexts, which hold their enabled circles: without it a
        /// disable reaches a member, and an enable returns their access, only when theirs expires, up to an hour
        /// later (#2054).  Not for use inside a transaction: the reset is immediate, so a context rebuilt before the
        /// commit would read the old row (a caller holding one would make the reset a post-commit action).
        /// </summary>
        public async Task SetDisabledAsync(GuidId circleId, bool disabled)
        {
            var circle = await GetCircleAsync(circleId);
            if (null == circle)
            {
                throw new OdinClientException($"Circle {circleId} does not exist", OdinClientErrorCode.CircleNotFound);
            }

            circle.Disabled = disabled;
            circle.LastUpdated = UnixTimeUtc.Now().milliseconds;
            await db.CircleCached.UpsertAsync(ToRecord(circle));
            await odinContextCache.ResetAsync();
        }

        public async Task<bool> IsEnabledAsync(GuidId circleId)
        {
            var circle = await GetCircleAsync(circleId);
            return !circle?.Disabled ?? false;
        }

        public async Task<CircleDefinition> GetCircleAsync(GuidId circleId)
        {
            var record = await db.CircleCached.GetAsync(circleId);
            if (record != null)
            {
                return FromRecord(record);
            }

            // Pre-v13 only.  After the move a missing row means the circle was deleted, and the blob
            // copy it left behind must not answer for it -- LegacyDefinitionStore says why the gate is
            // the version and not the miss.
            if (!await legacyStore.IsPreMoveAsync())
            {
                return null;
            }

            return (await legacyStore.ReadCircleDefinitionsAsync())
                .SingleOrDefault(c => (Guid)c.Id == (Guid)circleId);
        }

        /// <summary>
        /// Circles whose owning app wants members enrolled at the given moment.  Served straight from
        /// the indexed column -- this is the auto-connect hot path.
        /// </summary>
        public async Task<List<CircleDefinition>> GetCirclesByGrantOnAsync(CircleGrantOn grantOn)
        {
            var records = await db.CircleCached.GetByGrantOnAsync((int)grantOn);
            return records.Select(FromRecord).ToList();
        }

        public async Task<List<CircleDefinition>> GetCirclesAsync()
        {
            var circles = (await db.CircleCached.GetAllAsync()).Select(FromRecord).ToList();

            // Pre-v13 the definitions are still blob rows.  A union, for the same reason as the app
            // list: a circle written during the window is in the table and is the newer of the two.
            // GetCirclesByGrantOnAsync deliberately has no fallback -- a blob circle predates GrantOn,
            // so it is None, and None is never what that query asks for.
            if (await legacyStore.IsPreMoveAsync())
            {
                var known = circles.Select(c => (Guid)c.Id).ToHashSet();
                circles.AddRange((await legacyStore.ReadCircleDefinitionsAsync())
                    .Where(c => !known.Contains((Guid)c.Id)));
            }


            return circles;
        }

        /// <summary>
        /// Deletes a circle, if nothing depends on it.
        /// </summary>
        /// <remarks>
        /// Refused for any circle <see cref="AssertDeletableAsync"/> refuses, and for a circle with any
        /// member, identity or YouAuth domain -- deleting it would strand their grants.  <paramref name="deletingAppId"/>
        /// is the app deleting it (or uninstalling), null for the owner.
        /// </remarks>
        public async Task DeleteAsync(GuidId id, Guid? deletingAppId = null)
        {
            await AssertDeletableAsync(id, deletingAppId);

            var members = await db.CircleMemberCached.GetCircleMembersAsync(id);
            if (members.Count > 0)
            {
                throw new OdinClientException("Cannot delete a circle with members",
                    OdinClientErrorCode.CannotDeleteCircleWithMembers);
            }

            await db.CircleCached.DeleteAsync(id);
        }

        /// <summary>
        /// Throws unless the circle exists and may be deleted, members aside.  A circle the platform declares for an app
        /// may be deleted by that app (<paramref name="deletingAppId"/>, deleting it or uninstalling), and by the owner
        /// (null) when that app is an optional one.  A system app's (Chat's, Friends) is not the owner's nor another app's
        /// to delete, as the system app depends on it; it is the system app's own.
        /// </summary>
        // Any circle but a system app's declared one, which the system app depends on
        private static bool OwnerMayDelete(CircleDefinition circle) =>
            PlatformApps.TreeOwnerOfCircle(circle) is not { } treeOwner || Reserved.IsOptionalPlatformApp(treeOwner);

        public async Task AssertDeletableAsync(GuidId id, Guid? deletingAppId = null)
        {
            var circle = await GetCircleAsync(id);

            if (null == circle)
            {
                throw new OdinClientException($"Invalid circle {id}", OdinClientErrorCode.UnknownId);
            }

            // By the tree, not only the stored owner, which the owner may move: a system app's circle moved onto another
            // app is still the system app's
            if (PlatformApps.TreeOwnerOfCircle(circle) is not { } treeOwner)
            {
                return;
            }

            // The app holding it: its own declared circle, or an optional app's the owner moved onto it, which the owner
            // may delete too (as by uninstalling the app holding it)
            var mayGo = deletingAppId is { } appId
                ? circle.AppId == appId && (PlatformApps.IsDeclaredForItsApp(circle) || Reserved.IsOptionalPlatformApp(treeOwner))
                : OwnerMayDelete(circle);
            if (!mayGo)
            {
                throw new OdinClientException($"Circle {id} is a built-in circle and cannot be deleted",
                    OdinClientErrorCode.CannotDeleteBuiltInCircle);
            }
        }

        /// <summary>
        /// Throws unless <paramref name="appId"/> may put these drive grants on a circle it creates: on a drive it
        /// owns, any access it holds itself; on any other drive, Read alone, and only with that drive's storage key.
        /// </summary>
        /// <remarks>
        /// Every member the app adds is handed the circle's access out of the app's own -- write needs write, and
        /// read is sealed with a key only a reader has -- so holding what it grants is required either way, and a
        /// circle the app could never fill is refused here rather than at its first member.  Owning a drive does not
        /// give an app access to it; its registration does.
        /// <para>
        /// Read on another app's drive passes on only what the app can already see: a profile circle Chat makes,
        /// granting the Contacts app's ProfileDrive, as Family, Friends and Work do.  Write or React there would let
        /// the app's contacts change another app's data, so that stays the owner's to grant.
        /// </para>
        /// <para>
        /// A grant naming no drive is left to <see cref="AssertValidDriveGrantsAsync"/>, which refuses it.
        /// </para>
        /// </remarks>
        public Task AssertAppMayGrantDrivesAsync(IEnumerable<DriveGrantRequest> driveGrantRequests, Guid appId,
            IOdinContext odinContext)
        {
            var permissions = odinContext.PermissionsContext;
            return AssertMayGrantDrivesAsync(driveGrantRequests, appId,
                (driveId, permission) => permissions.HasDrivePermission(driveId, permission),
                permissions.HoldsDriveStorageKey);
        }

        /// <summary>
        /// As <see cref="AssertAppMayGrantDrivesAsync"/>, measured against the drive grants an app is being
        /// registered with rather than against the caller -- who, at install, is the owner and holds everything.
        /// </summary>
        /// <remarks>
        /// Read in a registration is the storage key: the app's grant is minted from the master key, so every drive
        /// it may read comes with its key.
        /// </remarks>
        public Task AssertRegistrationMayGrantDrivesAsync(IEnumerable<DriveGrantRequest> driveGrantRequests, Guid appId,
            IReadOnlyCollection<DriveGrantRequest> registeredDrives)
        {
            bool Holds(Guid driveId, DrivePermission permission) => registeredDrives.Any(d =>
                d.PermissionedDrive.Drive.Alias == driveId && d.PermissionedDrive.Permission.Includes(permission));

            return AssertMayGrantDrivesAsync(driveGrantRequests, appId, Holds,
                driveId => Holds(driveId, DrivePermission.Read));
        }

        private async Task AssertMayGrantDrivesAsync(IEnumerable<DriveGrantRequest> driveGrantRequests, Guid appId,
            Func<Guid, DrivePermission, bool> holds, Func<Guid, bool> holdsStorageKey)
        {
            foreach (var dgr in driveGrantRequests ?? [])
            {
                var granted = dgr?.PermissionedDrive;
                if (granted?.Drive?.Alias == null)
                {
                    continue;
                }

                Guid driveId = granted.Drive.Alias;
                if (!holds(driveId, granted.Permission))
                {
                    throw new OdinSecurityException(
                        $"App {appId} cannot grant {granted.Permission} on drive {granted.Drive}; it does not hold that access");
                }

                if ((await driveManager.GetDriveAsync(driveId))?.AppId == appId)
                {
                    continue;
                }

                if (granted.Permission != DrivePermission.Read || !holdsStorageKey(driveId))
                {
                    throw new OdinSecurityException(
                        $"App {appId} can grant only Read, with the storage key, on drive {granted.Drive}, which it does not own");
                }
            }
        }

        /// <summary>
        /// Throws unless every circle an app declares in its install request may be created with it.  Run before
        /// the registration is saved (#1939).
        /// </summary>
        /// <remarks>
        /// Before, because the install screen is shown once: a circle refused after the app was saved would never
        /// be offered again.  Bounded by the registration -- the drives and keys it grants the app -- since the
        /// caller is the owner.  The checks <see cref="CreateCircleInternalAsync"/> runs are run here too, so the
        /// create after the save cannot fail on anything checkable now.
        /// </remarks>
        public async Task AssertDeclaredCirclesAsync(IReadOnlyCollection<CreateAppCircleRequest> circles, Guid appId,
            IReadOnlyCollection<DriveGrantRequest> registeredDrives, PermissionSet registeredPermissions)
        {
            var heldKeys = registeredPermissions?.Keys ?? [];
            var slugs = new HashSet<OdinSlug>();
            var ids = new HashSet<Guid>();
            foreach (var circle in circles)
            {
                if (circle == null || string.IsNullOrWhiteSpace(circle.Name))
                {
                    throw new OdinClientException("A declared circle needs a name", OdinClientErrorCode.ArgumentError);
                }

                circle.AssertKind(heldKeys.Contains(PermissionKeys.ReadConnections), atInstall: true);
                await AssertDeclarableIdAsync(circle, appId);
                if (circle.Id is { } declaredId && !ids.Add(declaredId))
                {
                    throw new OdinClientException($"Circle id '{declaredId}' is declared twice", OdinClientErrorCode.ArgumentError);
                }

                // Required here, unlike on circles/create: a declared circle is one the app means to find again.
                var slug = OdinSlug.Required(circle.Slug, nameof(CreateAppCircleRequest.Slug));
                if (!slugs.Add(slug))
                {
                    throw new OdinClientException($"Circle slug '{slug}' is declared twice",
                        OdinClientErrorCode.ArgumentError);
                }

                var notHeld = (circle.Permissions?.Keys ?? []).Where(k => !heldKeys.Contains(k)).ToList();
                if (notHeld.Count > 0)
                {
                    throw new OdinSecurityException(
                        $"Circle '{circle.Slug}' grants permission keys the app is not registered with: {string.Join(", ", notHeld)}");
                }

                await AssertValidAsync(circle.Designation, circle.Permissions, circle.DriveGrants?.ToList(), mayGrantNothing: true);
                await AssertGrantRulesAsync(new CircleDefinition
                {
                    Name = circle.Name, DriveGrants = circle.DriveGrants, Permissions = circle.Permissions,
                    GrantOn = circle.GrantOn, Designation = circle.Designation
                });
                await AssertRegistrationMayGrantDrivesAsync(circle.DriveGrants, appId, registeredDrives);
            }
        }

        // A platform circle's id goes with its slug, which upgrades and a later install find it by
        private static void AssertPlatformCircleAtItsSlug(Guid id, OdinSlug slug)
        {
            if (Reserved.PlatformCircleSlugOf(id) is { } platformSlug && platformSlug != slug)
            {
                throw new OdinClientException($"Circle {id} is at slug '{platformSlug}', not '{slug}'", OdinClientErrorCode.ArgumentError);
            }
        }

        // Not another app's (the tree's) nor another circle's; this app's own at this slug is the one the install keeps
        private async Task AssertDeclarableIdAsync(CreateAppCircleRequest circle, Guid appId)
        {
            if (circle.Id is not { } id)
            {
                return;
            }

            if (id == Guid.Empty)
            {
                throw new OdinClientException("A declared circle's id can't be empty", OdinClientErrorCode.ArgumentError);
            }

            if (Reserved.WhyCircleIdIsReserved(id, appId) is { } why)
            {
                throw new OdinSecurityException($"App {appId} can't declare circle {id}: {why}");
            }

            AssertPlatformCircleAtItsSlug(id, circle.Slug);

            if (await GetCircleAsync(id) is { } there && !(there.AppId == appId && there.Slug == circle.Slug))
            {
                throw new OdinClientException($"A circle with id {id} is already there", OdinClientErrorCode.IdAlreadyExists);
            }

            // The app's circle already at this slug is the one the install keeps: under another id, the declared one
            // would quietly not be what other identities find.  Only a circle made for the app before it was installed
            // can be here (Community's, by the owner); an uninstall takes the app's circles with it
            if (circle.Slug.HasValue && await GetCircleByAppSlugAsync(appId, circle.Slug) is { } atSlug && atSlug.Id.Value != id)
            {
                throw new OdinClientException($"The app's circle '{circle.Slug}' is there under another id, {atSlug.Id}",
                    OdinClientErrorCode.IdAlreadyExists);
            }
        }

        /// <summary>
        /// Creates the circles an app declared in its install request, skipping any slug the app already holds.
        /// Returns the ids of the ones it created.
        /// </summary>
        /// <remarks>
        /// After the registration is saved, since a circle's owning app must exist.  Checked first by
        /// <see cref="AssertDeclaredCirclesAsync"/>; the remaining validation here is the same.
        /// </remarks>
        public async Task<List<Guid>> CreateDeclaredCirclesAsync(IEnumerable<CreateAppCircleRequest> circles, Guid appId)
        {
            var created = new List<Guid>();
            foreach (var circle in circles)
            {
                if (await GetCircleByAppSlugAsync(appId, OdinSlug.Required(circle.Slug, nameof(circle.Slug))) != null)
                {
                    continue;
                }

                var request = CreateCircleRequest.ForApp(appId, circle, circle.Id);
                await CreateCircleInternalAsync(request, mayGrantNothing: true);
                created.Add(request.Id);
            }

            return created;
        }

        public async Task AssertValidDriveGrantsAsync(IEnumerable<DriveGrantRequest> driveGrantRequests)
        {
            if (null == driveGrantRequests)
            {
                return;
            }

            foreach (var dgr in driveGrantRequests)
            {
                //fail if the drive is invalid
                var driveId = dgr.PermissionedDrive.Drive.Alias;

                if (driveId == null)
                {
                    throw new OdinClientException("Invalid drive specified on DriveGrantRequest", OdinClientErrorCode.InvalidGrantNonExistingDrive);
                }

                var drive = await driveManager.GetDriveAsync(driveId);

                if (drive == null)
                {
                    throw new OdinClientException(
                        $"DriveGrantRequest references non-existent drive {dgr.PermissionedDrive.Drive}",
                        OdinClientErrorCode.InvalidGrantNonExistingDrive);
                }

                //Allow access when OwnerOnly AND the only permission is Write or React; TODO: this defeats purpose of owneronly drive, i think
                var hasValidPermission = dgr.PermissionedDrive.Permission.HasFlag(DrivePermission.Write) ||
                                         dgr.PermissionedDrive.Permission.HasFlag(DrivePermission.React);
                if (drive.OwnerOnly && !hasValidPermission)
                {
                    throw new OdinSecurityException("Cannot grant access to owner-only drives to circles");
                }
            }
        }

        //

        private static bool GrantsNothing(CircleDefinition circle) =>
            !(circle.DriveGrants?.Any() ?? false) && !(circle.Permissions?.Keys?.Any() ?? false);

        /// <param name="mayGrantNothing">Declared at an app's install: the app's definition may have a circle that only
        /// marks who belongs, as Community's does.</param>
        private async Task AssertValidAsync(CircleDesignation designation, PermissionSet permissionSet,
            List<DriveGrantRequest> driveGrantRequests, bool mayGrantNothing = false)
        {
            bool hasDrives = driveGrantRequests?.Any() ?? false;
            bool hasPermissions = permissionSet?.Keys?.Any() ?? false;

            // An individual circle grants nothing, which every write asks (AssertGrantRulesAsync)
            if (designation == CircleDesignation.Individual)
            {
                return;
            }

            if (!hasPermissions && !hasDrives && !mayGrantNothing)
            {
                throw new OdinClientException("A circle must grant at least one drive or one permission",
                    OdinClientErrorCode.AtLeastOneDriveOrPermissionRequiredForCircle);
            }

            if (hasPermissions)
            {
                AssertValidPermissionSet(permissionSet);
            }

            if (hasDrives)
            {
                await AssertValidDriveGrantsAsync(driveGrantRequests);
            }
        }

        /// <summary>
        /// An individual circle has one member, <paramref name="joining"/> included when given: a second would get
        /// everything shared with the first (docs/file-access.md, "Sharing with one person").
        /// </summary>
        internal async Task AssertIndividualHasOneMemberAsync(Guid circleId, Guid? joining = null)
        {
            var members = (await db.CircleMemberCached.GetCircleMembersAsync(circleId)).Select(m => m.memberId);
            if (members.Append(joining ?? Guid.Empty).Where(m => m != Guid.Empty).Distinct().Count() > 1)
            {
                throw new OdinClientException($"Circle {circleId} is an individual circle, which has one member",
                    OdinClientErrorCode.ArgumentError);
            }
        }

        /// <summary>
        /// The rules on what a circle grants, asked on every write of a definition, validated or not: an individual circle
        /// grants nothing and enrols no one, and has one member (its member's other circles grant the drive and its share
        /// rows narrow that, so taking them out of those circles stops its shares at once: docs/file-access.md, "Sharing
        /// with one person"); an ambient circle hands out deposit capability only.
        /// </summary>
        private async Task AssertGrantRulesAsync(CircleDefinition circle)
        {
            if (circle.Designation == CircleDesignation.Individual)
            {
                AssertIndividualGrantsNothing((circle.DriveGrants?.Any() ?? false) || (circle.Permissions?.Keys?.Any() ?? false), circle.GrantOn);
                await AssertIndividualHasOneMemberAsync(circle.Id);
            }

            await AssertDepositOnlyIfAmbientAsync(circle);
        }

        private static void AssertIndividualGrantsNothing(bool grants, CircleGrantOn grantOn)
        {
            if (grants || grantOn != CircleGrantOn.None)
            {
                throw new OdinClientException("An individual circle grants nothing and enrols no one: its member's other circles grant",
                    OdinClientErrorCode.ArgumentError);
            }
        }

        /// <summary>
        /// A circle is individual from its creation to its deletion: one that became individual could already hold
        /// several members' keys, and one that stopped being individual could take more members, who would then get
        /// everything shared with its one person (docs/file-access.md, "Sharing with one person").
        /// </summary>
        internal static void AssertDesignationMayChange(CircleDefinition circle, CircleDesignation to)
        {
            if ((circle.Designation == CircleDesignation.Individual) != (to == CircleDesignation.Individual))
            {
                throw new OdinClientException($"Circle {circle.Id} is {circle.Designation} for good: a circle is individual from its creation",
                    OdinClientErrorCode.ArgumentError);
            }
        }

        /// <summary>
        /// The rules of individual circles <paramref name="update"/> must keep, asked before any member is re-granted
        /// for it (<c>CircleNetworkService.UpdateCircleDefinitionAsync</c>), so a refused update has changed nothing.
        /// </summary>
        public async Task AssertIndividualRulesKeptAsync(CircleDefinition update)
        {
            var existing = await GetCircleAsync(update.Id);
            if (existing == null)
            {
                return;
            }

            AssertDesignationMayChange(existing, update.Designation);
            if (update.Designation == CircleDesignation.Individual)
            {
                AssertIndividualGrantsNothing((update.DriveGrants?.Any() ?? false) || (update.Permissions?.Keys?.Any() ?? false), update.GrantOn);
            }
        }

        /// <summary>
        /// A circle that enrols without the owner present may hand out deposit capability and nothing
        /// else: write/react drive permissions, no read beyond drives that are already public, and no
        /// permission keys.
        /// </summary>
        /// <remarks>
        /// This is what makes "an unreviewed connection holds zero read keys" an enforced property rather
        /// than a convention.  It is checked when the definition is written -- not when the grant is
        /// minted -- for the same confused-deputy reason the drives-it-can-already-read rule is: an app
        /// can plant a definition, and the next owner-driven grant would mint it with the master key in
        /// scope.
        /// <para>
        /// Read is permitted on drives with <c>AllowAnonymousReads</c>, since a member gains nothing a
        /// stranger did not already have.  That carve-out is how connections keep decrypting public-drive
        /// content.
        /// </para>
        /// </remarks>
        public async Task AssertDepositOnlyIfAmbientAsync(CircleDefinition circle)
        {
            if (circle.GrantOn is not (CircleGrantOn.Connect or CircleGrantOn.OwnFlowConnect))
            {
                return;
            }

            if (circle.Permissions?.Keys?.Any() ?? false)
            {
                throw new OdinClientException(
                    $"Circle '{circle.Name}' enrols on connect and cannot carry permission keys; " +
                    "identity-wide keys are only mintable at the review.",
                    OdinClientErrorCode.CannotGrantKeysOnAmbientCircle);
            }

            foreach (var grant in circle.DriveGrants ?? [])
            {
                var permission = grant.PermissionedDrive.Permission;

                if (!permission.HasFlag(DrivePermission.Read))
                {
                    continue;
                }

                var drive = await driveManager.GetDriveAsync(grant.PermissionedDrive.Drive.Alias);

                if (drive is not { AllowAnonymousReads: true })
                {
                    throw new OdinClientException(
                        $"Circle '{circle.Name}' enrols on connect and cannot grant read on " +
                        $"{grant.PermissionedDrive.Drive}; read grants carry a storage key and are only " +
                        "mintable at the review.",
                        OdinClientErrorCode.CannotGrantReadOnAmbientCircle);
                }
            }
        }

        private void AssertValidPermissionSet(PermissionSet permissionSet)
        {
            if (permissionSet.Keys.Any(k => !PermissionKeyAllowance.IsValidCirclePermission(k)))
            {
                throw new OdinClientException("Invalid Permission key specified");
            }
        }

        /// <summary>
        /// Throws unless the app exists: one the platform ships, or one registered on this identity.
        /// </summary>
        /// <remarks>
        /// The owning app names who may administer the circle and complete its enrollments, and it is
        /// not changeable afterwards except by an explicit hand-over -- so a circle written against an
        /// app nobody registered is stuck.  Checked when the row is written rather than trusted.
        /// <para>
        /// Against the table rather than <c>IAppRegistrationService</c>, which depends on this service
        /// through <c>ExchangeGrantService</c>.  Provisioning never reaches this: it creates its circles
        /// with <c>skipValidation</c>.  The platform exemption is for the console naming a tree app the
        /// identity has not installed (Community before install) -- those may own a circle without a
        /// registration.
        /// </para>
        /// </remarks>
        private async Task AssertOwningAppExistsAsync(Guid appId)
        {
            // Not one the owner uninstalled (#2138): a circle left without its app couldn't go with it.  Installing the
            // app again comes first, as for its drives.
            if (Reserved.IsPlatformApp(appId))
            {
                if (await uninstalledApps.ContainsAsync(appId))
                {
                    throw new OdinClientException($"App {appId} was uninstalled; install it again first",
                        OdinClientErrorCode.OwningAppUninstalled);
                }

                return;
            }

            if (await db.AppRegistrations.GetAsync(appId) == null)
            {
                throw new OdinClientException($"No app is registered with id {appId}",
                    OdinClientErrorCode.AppNotRegistered);
            }
        }

        private async Task<CircleDefinition> CreateCircleInternalAsync(CreateCircleRequest request, bool skipValidation = false,
            bool mayGrantNothing = false)
        {
            // Every circle has an owner. A request that names no app is the owner acting as themselves --
            // a circle they made in the console -- which belongs to the owner-console app.  "The owner's
            // own" is then an owner rather than a null, so nothing has to treat absence as a meaning.
            var appId = request.AppId ?? OwnerConsoleApp.AppId;

            if (!skipValidation)
            {
                // Provisioning, which skips this, makes the platform's circles
                if (Reserved.WhyCircleIdIsReserved(request.Id, appId) is { } why)
                {
                    throw new OdinSecurityException($"Circle {request.Id} can't be made: {why}");
                }

                await AssertValidAsync(request.Designation, request.Permissions, request.DriveGrants?.ToList(), mayGrantNothing);
                await AssertOwningAppExistsAsync(appId);
            }

            if (null != await GetCircleAsync(request.Id))
            {
                throw new OdinClientException("Circle with Id already exists", OdinClientErrorCode.IdAlreadyExists);
            }

            var slug = await ResolveSlugAsync(request.Slug, request.Name, appId);
            if (!skipValidation)
            {
                AssertPlatformCircleAtItsSlug(request.Id, slug);
            }

            var now = UnixTimeUtc.Now().milliseconds;
            var circle = new CircleDefinition()
            {
                Id = request.Id,
                Created = now,
                LastUpdated = now,
                Name = request.Name,
                Slug = slug,
                Description = request.Description,
                DriveGrants = request.DriveGrants,
                Permissions = request.Permissions,
                AppId = appId,
                GrantOn = request.GrantOn,
                Designation = request.Designation,
                Emoji = request.Emoji
            };

            await AssertGrantRulesAsync(circle);

            // Insert only: an id is the caller's to name at an install, and a create that took it meanwhile is refused, not
            // overwritten.  ON CONFLICT DO NOTHING rather than a caught violation, which on Postgres aborts the transaction
            // the re-read below needs
            if (!await db.CircleCached.TryInsertAsync(ToRecord(circle)))
            {
                throw await GetCircleAsync(request.Id) != null
                    ? new OdinClientException("Circle with Id already exists", OdinClientErrorCode.IdAlreadyExists)
                    : SlugTaken(slug, appId);
            }

            return circle;
        }

        /// <summary>
        /// The circle <paramref name="appId"/> holds under <paramref name="slug"/>, or null.  A miss is never
        /// cached, so the loser of a race for a slug finds the winner on the re-read.
        /// </summary>
        public async Task<CircleDefinition> GetCircleByAppSlugAsync(Guid appId, OdinSlug slug)
        {
            var record = await db.CircleCached.GetByAppSlugAsync(appId, slug);
            return record == null ? null : FromRecord(record);
        }

        /// <summary>
        /// The slugs <paramref name="appId"/> already holds.  Ownerless circles count as the owner
        /// console's: the v18 -&gt; v19 upgrade stamps them to it.
        /// </summary>
        /// <remarks>Static so the v12 -&gt; v13 upgrade shares it, as it shares <see cref="ToRecord"/>.</remarks>
        internal static async Task<HashSet<OdinSlug>> SlugsHeldByAppAsync(IdentityDatabase db, Guid appId)
        {
            return (await db.CircleCached.GetAllAsync())
                .Where(r => (r.AppId ?? OwnerConsoleApp.AppId) == appId)
                .Select(r => new OdinSlug(r.CircleSlug))
                .ToHashSet();
        }

        /// <summary>
        /// The slug a new circle gets: the caller's, if it named one and the app does not hold it yet;
        /// otherwise one made from the name.
        /// </summary>
        private async Task<OdinSlug> ResolveSlugAsync(OdinSlug requested, string name, Guid appId)
        {
            if (!requested.HasValue)
            {
                return CircleSlugGenerator.Generate(name, await SlugsHeldByAppAsync(db, appId));
            }

            // One indexed lookup -- except for the owner console, whose ownerless circles the index cannot see
            // (a NULL never collides) but which v18 -> v19 stamps to it.
            var taken = OwnerConsoleApp.IsOwnerConsole(appId)
                ? (await SlugsHeldByAppAsync(db, appId)).Contains(requested)
                : await GetCircleByAppSlugAsync(appId, requested) != null;
            if (taken)
            {
                throw SlugTaken(requested, appId);
            }

            return requested;
        }

        private static OdinClientException SlugTaken(string slug, Guid appId) =>
            new($"Circle slug '{slug}' is already used by another circle of app {appId}",
                OdinClientErrorCode.CircleSlugTaken);

        /// <summary>
        /// Refuses moving <paramref name="circle"/> into <paramref name="appId"/> when that app already
        /// holds its slug.  The slug moves with the circle, unchanged: it is immutable once written.
        /// </summary>
        private async Task AssertSlugFreeInAppAsync(CircleDefinition circle, Guid appId)
        {
            if (!circle.Slug.HasValue)
            {
                return;
            }

            var holder = await GetCircleByAppSlugAsync(appId, circle.Slug);
            if (holder != null && holder.Id != circle.Id)
            {
                throw new OdinClientException(
                    $"Circle {circle.Id} cannot move to app {appId}: circle {holder.Id} already holds its slug '{circle.Slug}'",
                    OdinClientErrorCode.CircleSlugTaken);
            }
        }

        //

        internal static CircleRecord ToRecord(CircleDefinition definition)
        {
            var appId = definition.AppId;
            var slug = definition.Slug;
            var grantOn = definition.GrantOn;
            var designation = definition.Designation;
            var emoji = definition.Emoji;
            var isTreeDeclared = definition.IsTreeDeclared;
            var ownerMayDelete = definition.OwnerMayDelete;

            // Clear before serializing so the blob holds no second copy of what the columns own -- the
            // same trick ToConnectionsRecord uses for the grant collections. Restored immediately: the
            // caller's object is still live.
            definition.AppId = null;
            definition.Slug = default;
            definition.GrantOn = CircleGrantOn.None;
            definition.Designation = CircleDesignation.Personal;
            definition.Emoji = null;
            definition.IsTreeDeclared = false;
            definition.OwnerMayDelete = false;

            byte[] data;
            try
            {
                data = OdinSystemSerializer.Serialize(definition).ToUtf8ByteArray();
            }
            finally
            {
                definition.AppId = appId;
                definition.Slug = slug;
                definition.GrantOn = grantOn;
                definition.Designation = designation;
                definition.Emoji = emoji;
                definition.IsTreeDeclared = isTreeDeclared;
                definition.OwnerMayDelete = ownerMayDelete;
            }

            return new CircleRecord
            {
                circleId = definition.Id,
                circleName = definition.Name,
                data = data,
                AppId = appId,
                CircleSlug = slug.HasValue ? slug.Value : null, // the column refuses null; that check is the table's
                GrantOn = (int)grantOn,
                Designation = (int)designation,
                Emoji = emoji
            };
        }

        internal static CircleDefinition FromRecord(CircleRecord record)
        {
            var definition = OdinSystemSerializer.Deserialize<CircleDefinition>(record.data.ToStringFromUtf8Bytes());

            definition.AppId = record.AppId;
            definition.Slug = record.CircleSlug == null ? default : new OdinSlug(record.CircleSlug);
            definition.GrantOn = (CircleGrantOn)record.GrantOn;
            definition.Designation = (CircleDesignation)record.Designation;
            definition.Emoji = record.Emoji;

            // Derived from the catalogue, not the row: the tree changes with the build.
            definition.IsTreeDeclared = PlatformApps.IsTreeDeclaredCircle(definition);
            definition.OwnerMayDelete = OwnerMayDelete(definition);

            return definition;
        }
    }
}