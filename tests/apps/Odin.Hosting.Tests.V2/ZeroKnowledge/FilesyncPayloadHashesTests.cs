#nullable enable
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Hosting.Tests._Universal.ApiClient.Owner.DriveManagement;
using Odin.Services.Apps.Platform;
using Odin.Services.Configuration.VersionUpgrade.Version25tov26;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// Filesync's drive requires payload hashes: its clients always send them.  A drive made now has the setting however it is
/// made (<see cref="Reserved.SystemDriveRequiresPayloadHashes"/>); one made before gets it from the v25 → v26 upgrade.
/// </summary>
[TestFixture]
public class FilesyncPayloadHashesTests : V2Fixture
{
    [Test]
    public async Task TheFilesyncDriveRequiresPayloadHashes_EvenWhenTheRequestThatMakesItLeavesThatOut()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();

        // The owner's browser, or a console from before the setting, makes it from missing-drives without passing it on
        var missing = await ZkOwnerSteps.Client(frodo).GetMissingDrives();
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.OK), missing.Error?.Content);
        var request = missing.Content!.Single(d => d.TargetDrive == FilesyncApp.FilesyncDrive);
        Assert.That(request.RequirePayloadHashes, Is.True, "missing-drives gives the definition's setting");
        request.RequirePayloadHashes = false;
        request.ZkKeys = ZkBrowser.MakeDriveKeys(request.TargetDrive.Alias, zkMasterKey).Request;
        var created = await frodo.RefitFor<IRefitDriveManagement>().CreateDrive(request);
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), created.Error?.Content);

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

        await migration.RequireDefinedPayloadHashesAsync(ctx, CancellationToken.None);
        await migration.RequireDefinedPayloadHashesAsync(ctx, CancellationToken.None);
        await migration.ValidateUpgradeAsync(ctx, CancellationToken.None);

        Assert.That((await frodo.Admin.GetDrive(FilesyncApp.FilesyncDrive)).RequirePayloadHashes, Is.True);
    }

    [Test]
    public async Task TheUpgrade_PassesOnAnIdentityWithoutTheFilesyncDrive()
    {
        // Before the owner's first password login the browser hasn't made it
        var (frodo, _) = await ZeroKnowledgeFrodoAsync();
        var (scope, ctx) = await MigrationContextAsync(frodo);
        var migration = scope.Resolve<V25ToV26VersionMigrationService>();

        await migration.RequireDefinedPayloadHashesAsync(ctx, CancellationToken.None);
        await migration.ValidateUpgradeAsync(ctx, CancellationToken.None);
    }
}
