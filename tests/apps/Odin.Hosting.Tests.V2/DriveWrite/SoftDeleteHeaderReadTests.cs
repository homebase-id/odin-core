using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Drives.DriveCore.Storage;
using static Odin.Hosting.Tests.V2.DriveWrite.SoftDeleteBatchTests;

namespace Odin.Hosting.Tests.V2.DriveWrite;

/// <summary>
/// #2226: once a soft delete has answered, a header read returns the tombstone (deleted, a new version tag), not the file
/// as it was: a client that re-reads the header to retry an update must see that the file is gone. Regression guards:
/// they pass on main too, as they read only after the delete has answered, by when its removes have run.
/// CachedRowAfterCommitTests holds the window #2226 was in.
/// </summary>
[TestFixture]
public class SoftDeleteHeaderReadTests : V2Fixture
{
    [Test]
    public async Task AHeaderReadAfterASoftDeleteIsTheTombstoneEvenWhenItWasCached()
    {
        var (caller, owner, drive) = await SetupAsync();
        var file = await AppFileUploads.SeedTextFileAsync(owner, drive, "a file");

        var before = await AppFileUploads.HeaderAsync(owner, drive, file.FileId); // cached now
        await SoftDeleteAsync(caller, drive, file.FileId, before);

        AssertTombstone(await AppFileUploads.HeaderAsync(owner, drive, file.FileId), before, "read after the delete");
    }

    [Test]
    public async Task HeaderReadsDuringASoftDeleteEndAtTheTombstone()
    {
        var (caller, owner, drive) = await SetupAsync();
        for (var round = 0; round < 20; round++)
        {
            var file = await AppFileUploads.SeedTextFileAsync(owner, drive, $"file {round}");
            var before = await AppFileUploads.HeaderAsync(owner, drive, file.FileId);

            // Another client keeps reading the header while the delete runs, as Filesync's retry loop did
            using var stop = new CancellationTokenSource();
            var reads = new ConcurrentBag<Guid>();
            var reader = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var r = await caller.Drives.Reader.GetFileHeaderAsync(drive.Alias, file.FileId);
                    if (r.StatusCode == HttpStatusCode.OK)
                    {
                        reads.Add(r.Content!.FileMetadata.VersionTag);
                    }
                }
            });

            await SoftDeleteAsync(caller, drive, file.FileId, before);
            await stop.CancelAsync();
            await reader;

            AssertTombstone(await AppFileUploads.HeaderAsync(owner, drive, file.FileId), before,
                $"round {round}, after {reads.Count} concurrent reads");
        }
    }

    /// <summary>
    /// As in Filesync's live_dual (#2226): one client keeps renaming ten files (GET header, PATCH from its version, again
    /// on a mismatch) while another soft-deletes all ten in one batch. Once both are done, every header is a tombstone.
    /// </summary>
    [Test]
    public async Task RenamesRacingASoftDeleteBatchEndAtTheTombstones()
    {
        var (caller, owner, drive) = await SetupAsync();
        for (var round = 0; round < 30; round++)
        {
            var files = new List<Guid>();
            for (var i = 0; i < 10; i++)
            {
                files.Add((await AppFileUploads.SeedTextFileAsync(owner, drive, $"round {round} file {i}")).FileId);
            }

            using var stop = new CancellationTokenSource();
            var renamer = Task.Run(async () =>
            {
                var n = 0;
                while (!stop.IsCancellationRequested)
                {
                    foreach (var fileId in files)
                    {
                        var header = (await caller.Drives.Reader.GetFileHeaderAsync(drive.Alias, fileId)).Content;
                        if (header == null || header.FileState == FileState.Deleted)
                        {
                            continue;
                        }

                        var metadata = SampleMetadataData.CreateWithContent(100, $"renamed {n++}", AccessControlList.Anonymous);
                        metadata.VersionTag = header.FileMetadata.VersionTag;
                        await caller.Drives.Writer.UpdateFileByFileId(drive.Alias, fileId, new FileUpdateInstructionSetV2
                        {
                            Locale = UpdateLocale.Local,
                            TransferIv = ByteArrayUtil.GetRndByteArray(16),
                            Manifest = new UploadManifest { PayloadDescriptors = [] }
                        }, metadata, []);
                    }
                }
            });

            await Task.Delay(20);
            var delete = await caller.Drives.Writer.SoftDeleteBatch(drive.Alias, Batch(files.Select(id => File(id)).ToArray()));
            // IsSuccessful, not IsSuccessStatusCode: a 200 whose body could not be read leaves Content null with only Error set
            Assert.That(delete.IsSuccessful, Is.True, $"round {round}: {delete.StatusCode}, {delete.Error?.Content ?? delete.Error?.ToString()}");
            await stop.CancelAsync();
            await renamer;

            // A file the delete reports as deleted reads back as its tombstone (an unconditional delete can still lose to
            // a rename that lands between its read and its write: that one answers versionTagMismatch and stays)
            foreach (var fileId in delete.Content!.Results.Where(r => r.ErrorCode == null).Select(r => r.FileId))
            {
                var after = await AppFileUploads.HeaderAsync(owner, drive, fileId);
                Assert.That(after.FileState, Is.EqualTo(FileState.Deleted),
                    $"round {round}, file {fileId}: the delete answered deleted, the header now reads {after.FileState} at " +
                    $"{after.FileMetadata.VersionTag}");
            }
        }
    }

    //

    private async Task<(IV2Caller Caller, OwnerSession Owner, TargetDrive Drive)> SetupAsync()
    {
        var spec = CallerSpec.Owner(DriveSpec.Anon());
        var (caller, owner) = await SetupCallerWithOwner(spec);
        return (caller, owner, spec.TargetDrive);
    }

    private static async Task SoftDeleteAsync(IV2Caller caller, TargetDrive drive, Guid fileId, SharedSecretEncryptedFileHeader before)
    {
        var delete = await caller.Drives.Writer.SoftDeleteBatch(drive.Alias, Batch(File(fileId, before.FileMetadata.VersionTag)));
        Assert.That(delete.Content!.Results.Single().ErrorCode, Is.Null, delete.Error?.Content);
    }

    private static void AssertTombstone(SharedSecretEncryptedFileHeader after, SharedSecretEncryptedFileHeader before, string when)
    {
        Assert.That((after.FileState, after.FileMetadata.VersionTag == before.FileMetadata.VersionTag),
            Is.EqualTo((FileState.Deleted, false)),
            $"{when}: state {after.FileState}, version {after.FileMetadata.VersionTag} (before {before.FileMetadata.VersionTag})");
    }
}
