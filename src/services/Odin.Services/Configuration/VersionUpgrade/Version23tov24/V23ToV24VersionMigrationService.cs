using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core.Exceptions;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;

namespace Odin.Services.Configuration.VersionUpgrade.Version23tov24
{
    /// <summary>
    /// v23 → v24, optional (<see cref="DataUpgradeLevels"/>): each pre-installed or core app that is registered and not
    /// revoked gets the permission keys its definition lists and its registration lacks.  Nothing is taken away, and its
    /// drives and circles stay as they are.
    /// </summary>
    /// <remarks>
    /// A registration is made from the definition once, when the app is first registered (<see cref="Provisioner"/>), so
    /// a key a definition gains later reaches only new identities without this.
    /// </remarks>
    public class V23ToV24VersionMigrationService(
        ILogger<V23ToV24VersionMigrationService> logger,
        AppRegistrationService appRegistrationService,
        AppDriveService appDriveService)
    {
        public async Task AddDefinitionKeysAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();

            // The grant is made again from the master key, which needs the master-key copy of every drive an app made
            await appDriveService.EnsureOwnerKeyCopiesAsync(odinContext);

            foreach (var (app, missing) in await AppsMissingKeysAsync(odinContext))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // A creation adds to the same registration, read and written whole
                await using var appLock = await appDriveService.LockCreationsAsync(app.AppId);
                logger.LogInformation("Giving {app} the permission keys its definition lists: {keys}", app.Name,
                    string.Join(", ", missing));

                // UpdateAppPermissionsAsync replaces the whole grant, so its drives go back in as they are
                await appRegistrationService.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
                {
                    AppId = app.AppId,
                    PermissionSet = new PermissionSet((app.Grant.PermissionSet?.Keys ?? []).Concat(missing).ToList()),
                    Drives = app.Grant.DriveGrants.Select(g => new DriveGrantRequest { PermissionedDrive = g.PermissionedDrive })
                        .ToList()
                }, odinContext);
            }
        }

        public async Task ValidateUpgradeAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            cancellationToken.ThrowIfCancellationRequested();

            var behind = await AppsMissingKeysAsync(odinContext);
            if (behind.Count > 0)
            {
                throw new OdinSystemException(
                    $"App(s) {string.Join(", ", behind.Select(a => a.App.Name))} still lack keys their definition lists");
            }
        }

        // Revoked ones are left out: rewriting the grant would lift the revocation
        private async Task<List<(RedactedAppRegistration App, List<int> Missing)>> AppsMissingKeysAsync(IOdinContext odinContext)
        {
            var definitions = PlatformApps.Provisioned.ToDictionary(a => a.AppId);
            return (await appRegistrationService.GetRegisteredAppsAsync(odinContext))
                .Where(app => !app.IsRevoked && definitions.ContainsKey(app.AppId))
                .Select(app => (App: app, Missing: definitions[app.AppId].Permissions.Keys
                    .Except(app.Grant.PermissionSet?.Keys ?? []).ToList()))
                .Where(a => a.Missing.Count > 0)
                .ToList();
        }
    }
}
