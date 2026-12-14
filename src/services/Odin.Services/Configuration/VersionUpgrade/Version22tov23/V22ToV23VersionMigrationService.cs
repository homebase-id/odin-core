using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Odin.Core.Exceptions;
using Odin.Services.Authorization.Apps;
using Odin.Services.Base;

namespace Odin.Services.Configuration.VersionUpgrade.Version22tov23
{
    /// <summary>
    /// v22 → v23, optional (<see cref="DataUpgradeLevels"/>): each Feed channel the owner console made before the owner
    /// acted as the app goes on Feed's grant with every permission (<see cref="AppDriveService.GrantFeedItsChannelsAsync"/>).
    /// </summary>
    public class V22ToV23VersionMigrationService(AppDriveService appDriveService)
    {
        public Task GrantFeedItsChannelsAsync(IOdinContext odinContext, CancellationToken cancellationToken) =>
            appDriveService.GrantFeedItsChannelsAsync(odinContext, cancellationToken);

        public async Task ValidateUpgradeAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            cancellationToken.ThrowIfCancellationRequested();

            var ungranted = await appDriveService.UngrantedFeedChannelsAsync(odinContext);
            if (ungranted.Count > 0)
            {
                throw new OdinSystemException(
                    $"Feed channel drive(s) {string.Join(", ", ungranted.Select(d => d.Id))} are still not on Feed's grant");
            }
        }
    }
}
