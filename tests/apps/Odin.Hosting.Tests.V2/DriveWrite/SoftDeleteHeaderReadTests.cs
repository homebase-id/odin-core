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
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Drives.DriveCore.Storage;
using static Odin.Hosting.Tests.V2.DriveWrite.SoftDeleteBatchTests;

namespace Odin.Hosting.Tests.V2.DriveWrite;

/// <summary>
/// #2226: once a soft delete has answered, a header read returns the tombstone (deleted, a new version tag), not the file
/// as it was: a client that re-reads the header to retry an update must see that the file is gone.
/// </summary>
[TestFixture]
public class SoftDeleteHeaderReadTests : V2Fixture
{
    [Test]
    public async Task AHeaderReadAfterASoftDeleteIsTheTombstoneEvenWhenItWasCached()
    {
        var spec = CallerSpec.Owner(DriveSpec.Anon());
        var (caller, owner) = await SetupCallerWithOwner(spec);
        var drive = spec.TargetDrive;
        var file = await AppFileUploads.SeedTextFileAsync(owner, drive, "a file");

        var before = (await caller.Drives.Reader.GetFileHeaderAsync(drive.Alias, file.FileId)).Content!; // cached now
        var delete = await caller.Drives.Writer.SoftDeleteBatch(drive.Alias, Batch(File(file.FileId, before.FileMetadata.VersionTag)));
        Assert.That(delete.Content!.Results.Single().ErrorCode, Is.Null, delete.Error?.Content);

        var after = (await caller.Drives.Reader.GetFileHeaderAsync(drive.Alias, file.FileId)).Content!;
        Assert.That((after.FileState, after.FileMetadata.VersionTag == before.FileMetadata.VersionTag),
            Is.EqualTo((FileState.Deleted, false)),
            $"read after the delete: state {after.FileState}, version {after.FileMetadata.VersionTag} (before {before.FileMetadata.VersionTag})");
    }

    [Test]
    public async Task HeaderReadsDuringASoftDeleteEndAtTheTombstone()
    {
        var spec = CallerSpec.Owner(DriveSpec.Anon());
        var (caller, owner) = await SetupCallerWithOwner(spec);
        var drive = spec.TargetDrive;
        for (var round = 0; round < 20; round++)
        {
            var file = await AppFileUploads.SeedTextFileAsync(owner, drive, $"file {round}");
            var before = (await caller.Drives.Reader.GetFileHeaderAsync(drive.Alias, file.FileId)).Content!;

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

            var delete = await caller.Drives.Writer.SoftDeleteBatch(drive.Alias, Batch(File(file.FileId, before.FileMetadata.VersionTag)));
            Assert.That(delete.Content!.Results.Single().ErrorCode, Is.Null, delete.Error?.Content);
            await stop.CancelAsync();
            await reader;

            var after = (await caller.Drives.Reader.GetFileHeaderAsync(drive.Alias, file.FileId)).Content!;
            Assert.That((after.FileState, after.FileMetadata.VersionTag == before.FileMetadata.VersionTag),
                Is.EqualTo((FileState.Deleted, false)),
                $"round {round}, after {reads.Count} concurrent reads: state {after.FileState}, version {after.FileMetadata.VersionTag} " +
                $"(before {before.FileMetadata.VersionTag})");
        }
    }

    /// <summary>
    /// As in Filesync's live_dual (#2226): one client keeps renaming ten files (GET header, PATCH from its version, again
    /// on a mismatch) while another soft-deletes all ten in one batch. Once both are done, every header is a tombstone.
    /// </summary>
    [Test]
    public async Task RenamesRacingASoftDeleteBatchEndAtTheTombstones()
    {
        var spec = CallerSpec.Owner(DriveSpec.Anon());
        var (caller, owner) = await SetupCallerWithOwner(spec);
        var drive = spec.TargetDrive;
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
            var delete = await caller.Drives.Writer.SoftDeleteBatch(drive.Alias,
                new SoftDeleteBatchRequestV2 { Files = files.Select(id => File(id)).ToList() });
            Assert.That(delete.IsSuccessStatusCode, Is.True, delete.Error?.Content);
            await stop.CancelAsync();
            await renamer;

            // A file the delete reports as deleted reads back as its tombstone (an unconditional delete can still lose to
            // a rename that lands between its read and its write: that one answers versionTagMismatch and stays)
            foreach (var fileId in delete.Content!.Results.Where(r => r.ErrorCode == null).Select(r => r.FileId))
            {
                var after = (await caller.Drives.Reader.GetFileHeaderAsync(drive.Alias, fileId)).Content!;
                var result = delete.Content!.Results.Single(r => r.FileId == fileId);
                Assert.That(after.FileState, Is.EqualTo(FileState.Deleted),
                    $"round {round}, file {fileId}: the delete answered {result.ErrorCode?.ToString() ?? "deleted"}, " +
                    $"the header now reads {after.FileState} at {after.FileMetadata.VersionTag}");
            }
        }
    }
}
