#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core.Exceptions;
using Odin.Core.Storage.Database.Identity;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;

namespace Odin.Services.Configuration.VersionUpgrade.Version23tov24
{
    /// <summary>
    /// v23 → v24, optional (<see cref="DataUpgradeLevels"/>): each pre-installed or core app gets the permission keys and
    /// drive grants its definition gained since it was registered (<see cref="Provisioner.GrantWhatDefinitionsDeclareAsync"/>),
    /// and the circles Chat's client made move to Contacts (<see cref="MoveChatsCirclesToContactsAsync"/>).
    /// </summary>
    public class V23ToV24VersionMigrationService(
        Provisioner provisioner,
        CircleDefinitionService circleDefinitionService,
        CircleNetworkService circleNetworkService,
        AppRegistrationService appRegistrationService,
        UninstalledApps uninstalledApps,
        IdentityDatabase db,
        ILogger<V23ToV24VersionMigrationService> logger)
    {
        public Task GrantWhatDefinitionsDeclareAsync(IOdinContext odinContext, CancellationToken cancellationToken) =>
            provisioner.GrantWhatDefinitionsDeclareAsync(odinContext, cancellationToken);

        /// <summary>
        /// Moves each circle Chat owns that the platform declares for no app (the custom circles Chat's client made) to
        /// Contacts, which keeps the identity's people and general circles, through the owner's reassign: its members and
        /// queued enrollments go with it.  Only a circle Contacts can grant as it is: every key and drive grant it hands
        /// out Contacts holds already (the reassign's own test, so Contacts' grant is never rebuilt), a drive's key with a
        /// Read.  Not a Private Share circle (one-person, or with a share key), whose key only Chat's zero-knowledge key
        /// opens.  Nothing while Contacts isn't registered, is revoked or is being uninstalled.  A circle that can't move (a
        /// drive Contacts doesn't hold, its slug taken in Contacts) stays Chat's, logged; the reassign logs each one that
        /// moves.
        /// </summary>
        public async Task MoveChatsCirclesToContactsAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            if (await ContactsTakingCirclesAsync(odinContext) is not { } contacts)
            {
                return;
            }

            foreach (var listed in await ChatsCirclesForContactsAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Read again just before the move: Chat's client may have changed it, or given it a share key, since
                if (await circleDefinitionService.GetCircleAsync(listed.Id) is not { } circle || !await MovableAsync(circle))
                {
                    continue;
                }

                if (!HoldsWhatItGrants(contacts, circle))
                {
                    logger.LogWarning("Chat's circle {circle} stays Chat's: it grants what Contacts doesn't hold", circle.Name);
                    continue;
                }

                try
                {
                    await circleNetworkService.ReassignCircleOwningAppAsync(circle.Id, ContactsApp.AppId, odinContext);
                }
                catch (Exception e) when (e is OdinClientException or OdinSecurityException or CryptographicException)
                {
                    logger.LogWarning(e, "Chat's circle {circle} stays Chat's: it couldn't move to Contacts", circle.Name);
                }
            }
        }

        /// <summary>
        /// Names the apps still behind their definition, and Chat's circles still Chat's, without failing: what couldn't be
        /// done was logged and left, so that it doesn't hold back the steps after this one.
        /// </summary>
        public async Task ValidateUpgradeAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            cancellationToken.ThrowIfCancellationRequested();

            var behind = await provisioner.AppsBehindTheirDefinitionsAsync(odinContext);
            if (behind.Count > 0)
            {
                logger.LogWarning("App(s) {apps} still lack what their definition declares",
                    string.Join(", ", behind.Select(a => a.App.Name)));
            }

            var left = await ChatsCirclesForContactsAsync();
            if (left.Count > 0)
            {
                logger.LogWarning(await ContactsTakingCirclesAsync(odinContext) == null
                        ? "Chat's circle(s) {circles} stay Chat's: Contacts isn't registered, is revoked or is being uninstalled"
                        : "Chat's circle(s) {circles} stay Chat's: logged above",
                    string.Join(", ", left.Select(c => c.Name)));
            }
        }

        internal async Task<List<CircleDefinition>> ChatsCirclesForContactsAsync()
        {
            var circles = new List<CircleDefinition>();
            foreach (var circle in await circleDefinitionService.GetCirclesAsync())
            {
                if (await MovableAsync(circle))
                {
                    circles.Add(circle);
                }
            }

            return circles;
        }

        // Chat's, the platform's for no app, and not Private Share (one-person, or with a share key), whose key only Chat's
        // zero-knowledge key opens
        private async Task<bool> MovableAsync(CircleDefinition circle) =>
            circle.AppId == ChatApp.AppId && !Reserved.IsTreeDeclaredCircle(circle) &&
            circle.Designation != CircleDesignation.Individual &&
            (await db.CircleCached.GetAsync(circle.Id))?.appKeyLockedShareKey == null;

        private async Task<RedactedAppRegistration?> ContactsTakingCirclesAsync(IOdinContext odinContext) =>
            await appRegistrationService.GetAppRegistration(ContactsApp.AppId, odinContext) is { IsRevoked: false } contacts &&
            !await uninstalledApps.ContainsAsync(ContactsApp.AppId)
                ? contacts
                : null;

        // As CircleNetworkService.GrantAppTheCirclesDrivesAsync judges it (the last grant on a drive, every wanted bit), so
        // a circle that passes here makes the reassign leave Contacts' grant alone
        private static bool HoldsWhatItGrants(RedactedAppRegistration app, CircleDefinition circle) =>
            (circle.Permissions?.Keys ?? []).All((app.Grant?.PermissionSet?.Keys ?? []).Contains) &&
            (circle.DriveGrants ?? []).All(wanted =>
                (app.Grant?.DriveGrants ?? []).LastOrDefault(g => g.PermissionedDrive.Drive == wanted.PermissionedDrive.Drive) is { } held &&
                (held.PermissionedDrive.Permission & wanted.PermissionedDrive.Permission) == wanted.PermissionedDrive.Permission &&
                (held.HasStorageKey || held.IsZeroKnowledge || !StorageDrive.PermissionNeedsKey(wanted.PermissionedDrive.Permission)));
    }
}
