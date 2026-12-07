using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core.Time;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;

namespace Odin.Hosting.Tests.V2.DriveWrite;

/// <summary>
/// #2230: a soft delete of a file that is already a tombstone leaves the tombstone as it is, so the change feed sees the
/// file deleted once, and answers as a delete does. The soft-delete batch is covered in <see cref="SoftDeleteBatchTests"/>.
/// </summary>
[TestFixture]
public class SoftDeleteTombstoneTests : V2Fixture
{
    [Test]
    public async Task AV1DeleteOfATombstoneLeavesItAsItIs()
    {
        var spec = CallerSpec.Owner(DriveSpec.Anon());
        var (_, owner) = await SetupCallerWithOwner(spec);
        var file = await AppFileUploads.SeedTextFileAsync(owner, spec.TargetDrive, "deleted twice");
        await AppFileUploads.SoftDeleteAsync(owner, file);
        var tombstone = (await AppFileUploads.FeedAsync(owner, spec.TargetDrive))[file.FileId];

        var again = await owner.V1.Drive.SoftDeleteFile(new ExternalFileIdentifier { FileId = file.FileId, TargetDrive = spec.TargetDrive });

        Assert.That((again.StatusCode, again.Content?.LocalFileDeleted, again.Content?.LocalFileNotFound),
            Is.EqualTo((HttpStatusCode.OK, (bool?)true, (bool?)false)), again.Error?.Content);
        var after = (await AppFileUploads.FeedAsync(owner, spec.TargetDrive))[file.FileId];
        Assert.That((after.FileState, after.VersionTag, after.Updated), Is.EqualTo((FileState.Deleted, tombstone.VersionTag, tombstone.Updated)),
            "one tombstone: the second delete wrote none of its own");
    }

    [Test]
    public async Task AV2DeleteOfATombstoneLeavesItAsItIsAndAnswersItsTimes()
    {
        var spec = CallerSpec.App(DriveSpec.Anon(), DrivePermission.Write);
        var (caller, owner) = await SetupCallerWithOwner(spec);
        var file = await AppFileUploads.SeedTextFileAsync(owner, spec.TargetDrive, "deleted twice");
        var first = await caller.Drives.Writer.SoftDeleteFile(spec.TargetDrive.Alias, file.FileId);
        Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK), first.Error?.Content);
        var tombstone = (await AppFileUploads.FeedAsync(owner, spec.TargetDrive))[file.FileId];

        var again = await caller.Drives.Writer.SoftDeleteFile(spec.TargetDrive.Alias, file.FileId);

        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK), again.Error?.Content);
        Assert.That((again.Content!.LocalFileDeleted, again.Content.Updated, again.Content.VersionUpdated),
            Is.EqualTo((true, (UnixTimeUtc?)tombstone.Updated, first.Content!.VersionUpdated)), "the tombstone's own times");
        var after = (await AppFileUploads.FeedAsync(owner, spec.TargetDrive))[file.FileId];
        Assert.That((after.FileState, after.VersionTag, after.Updated), Is.EqualTo((FileState.Deleted, tombstone.VersionTag, tombstone.Updated)),
            "one tombstone: the second delete wrote none of its own");
    }
}
