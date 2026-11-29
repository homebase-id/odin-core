using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core.Exceptions;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using static Odin.Hosting.Tests.V2.DriveWrite.SoftDeleteBatchTests;

namespace Odin.Hosting.Tests.V2.DriveWrite;

/// <summary>
/// #2227: a soft delete that names no version deletes the file at whatever version it is, also when another write lands
/// between the server's read of the file and its tombstone write.  The server is made to read the file as it was before
/// an edit (<see cref="V2Fixture.ServeStaleHeaderRowAsync"/>), which is what that race leaves it with: the tombstone
/// write is refused, and the entry stays until the file's next write, so only a re-read past the cache gets through.
/// </summary>
[TestFixture]
public class SoftDeleteRacingUpdatesTests : V2Fixture
{
    [Test]
    public async Task ADeleteWithoutAVersionDeletesAFileEditedSinceItWasRead()
    {
        var spec = CallerSpec.Owner(DriveSpec.Anon());
        var (caller, owner) = await SetupCallerWithOwner(spec);
        var drive = spec.TargetDrive;
        var file = await AppFileUploads.SeedTextFileAsync(owner, drive, "before the edit");
        var beforeTheEdit = await HeaderRowAsync(owner, drive.Alias, file.FileId);

        var metadata = SampleMetadataData.CreateWithContent(100, "the edit", AccessControlList.Anonymous);
        var edit = await owner.V1.Drive.UpdateExistingMetadata(new ExternalFileIdentifier { FileId = file.FileId, TargetDrive = drive },
            file.NewVersionTag, metadata);
        Assert.That(edit.StatusCode, Is.EqualTo(HttpStatusCode.OK), edit.Error?.Content);

        await ServeStaleHeaderRowAsync(owner, beforeTheEdit);
        var delete = await caller.Drives.Writer.SoftDeleteBatch(drive.Alias, Batch(File(file.FileId)));

        Assert.That(delete.IsSuccessStatusCode, Is.True, delete.Error?.Content);
        Assert.That(delete.Content!.Results.Select(r => (r.FileId, r.ErrorCode)), Is.EqualTo(new[] { (file.FileId, (OdinClientErrorCode?)null) }),
            "the file is deleted, not refused for a version the caller never named");
        await ForgetCachedHeaderRowsAsync(owner);
        var after = await AppFileUploads.HeaderAsync(owner, drive, file.FileId);
        Assert.That(after.FileState, Is.EqualTo(FileState.Deleted), $"the header reads {after.FileState} at {after.FileMetadata.VersionTag}");
    }

    [Test]
    public async Task ADeleteThatLosesToAnotherDeleteLeavesItsTombstoneAsItIs()
    {
        var spec = CallerSpec.Owner(DriveSpec.Anon());
        var (caller, owner) = await SetupCallerWithOwner(spec);
        var drive = spec.TargetDrive;
        var file = await AppFileUploads.SeedTextFileAsync(owner, drive, "deleted twice");
        var beforeTheDelete = await HeaderRowAsync(owner, drive.Alias, file.FileId);

        var first = await caller.Drives.Writer.SoftDeleteBatch(drive.Alias, Batch(File(file.FileId)));
        Assert.That(first.IsSuccessStatusCode, Is.True, first.Error?.Content);
        Assert.That(first.Content!.Results.Single().ErrorCode, Is.Null);
        var tombstone = await HeaderRowAsync(owner, drive.Alias, file.FileId);

        // The second delete reads the file as it was before the first, as if both had read it at once
        await ForgetCachedHeaderRowsAsync(owner);
        await ServeStaleHeaderRowAsync(owner, beforeTheDelete);
        var second = await caller.Drives.Writer.SoftDeleteBatch(drive.Alias, Batch(File(file.FileId)));

        Assert.That(second.IsSuccessStatusCode, Is.True, second.Error?.Content);
        var answer = second.Content!.Results.Single();
        Assert.That(answer.ErrorCode, Is.Null);
        await ForgetCachedHeaderRowsAsync(owner);
        var after = await HeaderRowAsync(owner, drive.Alias, file.FileId);
        Assert.That((after.hdrVersionTag, after.modified), Is.EqualTo((tombstone.hdrVersionTag, tombstone.modified)),
            "one tombstone: the second delete wrote none of its own");
        Assert.That((answer.Updated, answer.VersionUpdated), Is.EqualTo((first.Content!.Results.Single().Updated, first.Content!.Results.Single().VersionUpdated)),
            "the second delete answers the first one's tombstone times");
    }

    [Test]
    public async Task ADeleteWhoseFileWasHiddenFromTheCallerSinceItWasReadIsNotFound()
    {
        var spec = CallerSpec.Guest(DriveSpec.Anon(), DrivePermission.Write);
        var (caller, owner) = await SetupCallerWithOwner(spec);
        var drive = spec.TargetDrive;
        var file = await AppFileUploads.SeedTextFileAsync(owner, drive, "visible to the guest");
        var beforeTheEdit = await HeaderRowAsync(owner, drive.Alias, file.FileId);

        // The write the delete loses to also hides the file from the guest
        var metadata = SampleMetadataData.CreateWithContent(100, "owner only now", AccessControlList.OwnerOnly);
        var edit = await owner.V1.Drive.UpdateExistingMetadata(new ExternalFileIdentifier { FileId = file.FileId, TargetDrive = drive },
            file.NewVersionTag, metadata);
        Assert.That(edit.StatusCode, Is.EqualTo(HttpStatusCode.OK), edit.Error?.Content);

        await ServeStaleHeaderRowAsync(owner, beforeTheEdit);
        var delete = await caller.Drives.Writer.SoftDeleteBatch(drive.Alias, Batch(File(file.FileId)));

        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        Assert.That(delete.Content!.Results.Single().ErrorCode, Is.EqualTo(OdinClientErrorCode.FileNotFound),
            "missing, as the batch answers a file hidden from the caller");
        await ForgetCachedHeaderRowsAsync(owner);
        Assert.That((await AppFileUploads.HeaderAsync(owner, drive, file.FileId)).FileState, Is.EqualTo(FileState.Active));
    }
}
