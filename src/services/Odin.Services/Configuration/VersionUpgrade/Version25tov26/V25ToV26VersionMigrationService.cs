using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Odin.Core.Exceptions;
using Odin.Services.Apps.Platform;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;

namespace Odin.Services.Configuration.VersionUpgrade.Version25tov26
{
    /// <summary>
    /// v25 → v26, optional (<see cref="DataUpgradeLevels"/>): each system drive whose definition requires payload hashes
    /// (Filesync's) gets the setting, on an identity that has the drive.  One made since is created with it
    /// (<see cref="Reserved.SystemDriveRequiresPayloadHashes"/>).
    /// </summary>
    public class V25ToV26VersionMigrationService(IDriveManager driveManager)
    {
        public async Task RequireDefinedPayloadHashesAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            foreach (var drive in await DrivesStillWithoutAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                await driveManager.SetDriveRequirePayloadHashesAsync(drive.Id, true, odinContext);
            }
        }

        public async Task ValidateUpgradeAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            cancellationToken.ThrowIfCancellationRequested();

            var left = await DrivesStillWithoutAsync();
            if (left.Count > 0)
            {
                throw new OdinSystemException(
                    $"Drive(s) {string.Join(", ", left.Select(d => d.Id))} still don't require payload hashes");
            }
        }

        private async Task<List<StorageDrive>> DrivesStillWithoutAsync()
        {
            var drives = new List<StorageDrive>();
            foreach (var definition in PlatformApps.SeededDrives.Where(d => d.RequirePayloadHashes))
            {
                var drive = await driveManager.GetDriveAsync(definition.TargetDrive.Alias);
                if (drive is { RequirePayloadHashes: false })
                {
                    drives.Add(drive);
                }
            }

            return drives;
        }
    }
}
