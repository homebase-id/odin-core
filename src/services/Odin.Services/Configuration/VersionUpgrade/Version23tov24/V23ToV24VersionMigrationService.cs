using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core.Exceptions;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Base;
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
        ILogger<V23ToV24VersionMigrationService> logger)
    {
        public Task GrantWhatDefinitionsDeclareAsync(IOdinContext odinContext, CancellationToken cancellationToken) =>
            provisioner.GrantWhatDefinitionsDeclareAsync(odinContext, cancellationToken);

        /// <summary>
        /// Moves each circle Chat owns that the platform doesn't declare for it (the custom circles Chat's client made) to
        /// Contacts, which keeps the identity's people and general circles, through the owner's reassign: its members and
        /// queued enrollments go with it.  Nothing while Contacts isn't registered, is revoked or is being uninstalled.  A
        /// circle that can't move (its slug taken in Contacts, say) stays Chat's; the reassign logs each one that moves.
        /// </summary>
        public async Task MoveChatsCirclesToContactsAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            if (!await ContactsTakesCirclesAsync(odinContext))
            {
                return;
            }

            foreach (var circle in await ChatsCirclesForContactsAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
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
        /// Names the apps still behind their definition, without failing: an app whose grant couldn't be made again was logged and
        /// left, so that it doesn't hold back the steps after this one.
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
                logger.LogWarning("Chat's circle(s) {circles} stay Chat's", string.Join(", ", left.Select(c => c.Name)));
            }
        }

        internal async Task<List<CircleDefinition>> ChatsCirclesForContactsAsync() =>
            (await circleDefinitionService.GetCirclesAsync())
            .Where(c => c.AppId == ChatApp.AppId && !Reserved.IsDeclaredForItsApp(c))
            .ToList();

        private async Task<bool> ContactsTakesCirclesAsync(IOdinContext odinContext) =>
            await appRegistrationService.GetAppRegistration(ContactsApp.AppId, odinContext) is { IsRevoked: false } &&
            !await uninstalledApps.ContainsAsync(ContactsApp.AppId);
    }
}
