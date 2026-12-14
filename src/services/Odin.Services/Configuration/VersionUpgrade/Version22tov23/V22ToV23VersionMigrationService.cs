using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Odin.Core.Exceptions;
using Odin.Services.Authorization.Apps;
using Odin.Services.Base;

namespace Odin.Services.Configuration.VersionUpgrade.Version22tov23
{
    /// <summary>
    /// v22 → v23, optional (<see cref="DataUpgradeLevels"/>): each drive the owner made for a registered app before the
    /// owner acted as the app goes on the app's grant with every permission (<see cref="AppDriveService.GrantAppsTheirOwnDrivesAsync"/>),
    /// a Feed channel the owner console made among them.
    /// </summary>
    public class V22ToV23VersionMigrationService(AppDriveService appDriveService)
    {
        public Task GrantAppsTheirOwnDrivesAsync(IOdinContext odinContext, CancellationToken cancellationToken) =>
            appDriveService.GrantAppsTheirOwnDrivesAsync(odinContext, cancellationToken);

        public async Task ValidateUpgradeAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            cancellationToken.ThrowIfCancellationRequested();

            var ungranted = await appDriveService.UngrantedOwnDrivesAsync(odinContext);
            if (ungranted.Count > 0)
            {
                throw new OdinSystemException(
                    $"Drive(s) {string.Join(", ", ungranted.Select(d => d.Id))} are still not on their own app's grant");
            }
        }
    }
}
