#nullable enable
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Services.Apps.Platform;
using Odin.Services.Configuration.VersionUpgrade.Version25tov26;
using Odin.Services.Drives.Management;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// Filesync's drive requires payload hashes: its clients always send them.  A drive made now has the setting from its
/// definition; one made before gets it from the v25 → v26 upgrade.
/// </summary>
[TestFixture]
public class FilesyncPayloadHashesTests : V2Fixture
{
    [Test]
    public async Task ANewIdentitysFilesyncDriveRequiresPayloadHashes()
    {
        // The owner's browser makes it at the first password login, with the settings missing-drives gives
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);

        Assert.That((await frodo.Admin.GetDrive(FilesyncApp.FilesyncDrive)).RequirePayloadHashes, Is.True);
    }

    [Test]
    public async Task TheUpgrade_MakesAnExistingFilesyncDriveRequirePayloadHashes()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        // As a drive made before the setting has it
        await frodo.Admin.SetRequirePayloadHashes(FilesyncApp.FilesyncDrive, false);
        Assert.That((await frodo.Admin.GetDrive(FilesyncApp.FilesyncDrive)).RequirePayloadHashes, Is.False, "precondition");

        var (scope, ctx) = await MigrationContextAsync(frodo);
        var migration = scope.Resolve<V25ToV26VersionMigrationService>();
        Assert.ThrowsAsync<Odin.Core.Exceptions.OdinSystemException>(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None),
            "the check before the step finds the drive without it");

        await migration.RequireFilesyncPayloadHashesAsync(ctx, CancellationToken.None);
        await migration.RequireFilesyncPayloadHashesAsync(ctx, CancellationToken.None);
        await migration.ValidateUpgradeAsync(ctx, CancellationToken.None);

        Assert.That((await frodo.Admin.GetDrive(FilesyncApp.FilesyncDrive)).RequirePayloadHashes, Is.True);
    }

    [Test]
    public async Task TheUpgrade_PassesOnAnIdentityWithoutTheFilesyncDrive()
    {
        // Before the owner's first password login the browser hasn't made it
        var frodo = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(frodo);
        Assert.That(await scope.Resolve<IDriveManager>().GetDriveAsync(FilesyncApp.FilesyncDrive.Alias), Is.Null, "precondition");
        var migration = scope.Resolve<V25ToV26VersionMigrationService>();

        await migration.RequireFilesyncPayloadHashesAsync(ctx, CancellationToken.None);
        await migration.ValidateUpgradeAsync(ctx, CancellationToken.None);
    }
}
