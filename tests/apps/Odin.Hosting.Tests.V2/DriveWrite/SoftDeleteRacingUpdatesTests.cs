using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Drives.FileSystem.Base.Upload;
using static Odin.Hosting.Tests.V2.DriveWrite.SoftDeleteBatchTests;

namespace Odin.Hosting.Tests.V2.DriveWrite;

/// <summary>
/// #2227: a soft delete that names no version deletes the file at whatever version it is, also when an update lands
/// between the server's read of the file and its tombstone write.
/// </summary>
[TestFixture]
public class SoftDeleteRacingUpdatesTests : V2Fixture
{
    [Test]
    public async Task ADeleteWithoutAVersionDeletesEveryFileWhileAnotherClientKeepsUpdatingThem()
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

            // Another client renames the files over and over: GET the header, PATCH from its version
            using var stop = new CancellationTokenSource();
            var updater = Task.Run(async () =>
            {
                var n = 0;
                while (!stop.IsCancellationRequested)
                {
                    foreach (var fileId in files)
                    {
                        var header = (await owner.Drives.Reader.GetFileHeaderAsync(drive.Alias, fileId)).Content;
                        if (header == null || header.FileState == FileState.Deleted)
                        {
                            continue;
                        }

                        var metadata = SampleMetadataData.CreateWithContent(100, $"renamed {n++}", AccessControlList.Anonymous);
                        metadata.VersionTag = header.FileMetadata.VersionTag;
                        await owner.Drives.Writer.UpdateFileByFileId(drive.Alias, fileId, new FileUpdateInstructionSetV2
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
            await stop.CancelAsync();
            await updater;

            Assert.That(delete.IsSuccessStatusCode, Is.True, delete.Error?.Content);
            foreach (var result in delete.Content!.Results)
            {
                var after = (await caller.Drives.Reader.GetFileHeaderAsync(drive.Alias, result.FileId)).Content!;
                Assert.That((result.ErrorCode, after.FileState), Is.EqualTo(((OdinClientErrorCode?)null, FileState.Deleted)),
                    $"round {round}, file {result.FileId}: the header reads {after.FileState} at {after.FileMetadata.VersionTag}");
            }
        }
    }
}
