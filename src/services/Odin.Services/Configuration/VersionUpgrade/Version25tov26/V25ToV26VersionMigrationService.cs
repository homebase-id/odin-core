#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Odin.Core.Exceptions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;

namespace Odin.Services.Configuration.VersionUpgrade.Version25tov26
{
    /// <summary>
    /// v25 → v26, optional (<see cref="DataUpgradeLevels"/>): Filesync's drive requires payload hashes, where the identity
    /// has it.  One made since gets the setting from its definition, which the owner's browser passes on.
    /// </summary>
    public class V25ToV26VersionMigrationService(IDriveManager driveManager)
    {
        // A frozen copy (FilesyncApp.FilesyncDrive): the drive this version changes, whatever the app definitions say later
        private static readonly TargetDrive FilesyncDrive = new()
        {
            Alias = Guid.Parse("cfceb937-b868-496b-91cb-3402f18320f8"),
            Type = Guid.Parse("5da48122-e946-487a-8b9d-589642f3c91d")
        };

        public async Task RequireFilesyncPayloadHashesAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await DriveStillWithoutAsync() is { } drive)
            {
                await driveManager.SetDriveRequirePayloadHashesAsync(drive.Id, true, odinContext);
            }
        }

        public async Task ValidateUpgradeAsync(IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            cancellationToken.ThrowIfCancellationRequested();

            if (await DriveStillWithoutAsync() != null)
            {
                throw new OdinSystemException("Filesync's drive still doesn't require payload hashes");
            }
        }

        private async Task<StorageDrive?> DriveStillWithoutAsync() =>
            await driveManager.GetDriveAsync(FilesyncDrive.Alias) is { RequirePayloadHashes: false } drive &&
            drive.TargetDriveInfo == FilesyncDrive
                ? drive
                : null;
    }
}
