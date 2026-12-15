using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Services.Apps.Platform;
using Odin.Services.Base;

namespace Odin.Services.Configuration.VersionUpgrade.Version23tov24
{
    /// <summary>
    /// v23 → v24, optional (<see cref="DataUpgradeLevels"/>): each pre-installed or core app gets the permission keys and
    /// drive grants its definition gained since it was registered (<see cref="Provisioner.GrantWhatDefinitionsDeclareAsync"/>),
    /// and the circles Chat's client made move to Contacts (<see cref="Provisioner.MoveChatsCirclesToContactsAsync"/>).
    /// </summary>
    public class V23ToV24VersionMigrationService(Provisioner provisioner, ILogger<V23ToV24VersionMigrationService> logger)
    {
        public Task GrantWhatDefinitionsDeclareAsync(IOdinContext odinContext, CancellationToken cancellationToken) =>
            provisioner.GrantWhatDefinitionsDeclareAsync(odinContext, cancellationToken);

        public Task MoveChatsCirclesToContactsAsync(IOdinContext odinContext, CancellationToken cancellationToken) =>
            provisioner.MoveChatsCirclesToContactsAsync(odinContext, cancellationToken);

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

            var left = await provisioner.ChatsCirclesForContactsAsync();
            if (left.Count > 0)
            {
                logger.LogWarning("Chat's circle(s) {circles} stay Chat's", string.Join(", ", left.Select(c => c.Name)));
            }
        }
    }
}
