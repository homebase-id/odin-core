using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Services.Apps.Platform;
using Odin.Services.Base;

namespace Odin.Services.Configuration.VersionUpgrade.Version23tov24
{
    /// <summary>
    /// v23 → v24, optional (<see cref="DataUpgradeLevels"/>): each pre-installed or core app gets the permission keys its
    /// definition gained since it was registered (<see cref="Provisioner.AddDefinitionKeysAsync"/>).
    /// </summary>
    public class V23ToV24VersionMigrationService(Provisioner provisioner, ILogger<V23ToV24VersionMigrationService> logger)
    {
        public Task AddDefinitionKeysAsync(IOdinContext odinContext, CancellationToken cancellationToken) =>
            provisioner.AddDefinitionKeysAsync(odinContext, cancellationToken);

        /// <summary>
        /// Names the apps still missing keys, without failing: an app whose grant couldn't be made again was logged and
        /// left, so that it doesn't hold back the steps after this one.
        /// </summary>
        public async Task ValidateUpgradeAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            cancellationToken.ThrowIfCancellationRequested();

            var behind = await provisioner.AppsMissingDefinitionKeysAsync(odinContext);
            if (behind.Count > 0)
            {
                logger.LogWarning("App(s) {apps} still lack keys their definition lists",
                    string.Join(", ", behind.Select(a => a.App.Name)));
            }
        }
    }
}
