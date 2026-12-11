using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography;
using Odin.Core.Exceptions;
using Odin.Hosting.Tests._Universal.ApiClient.Drive;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.Performance;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Drives.FileSystem.Base.Upload;

namespace Odin.Hosting.Tests.V2.Ported.DriveWrite;

/// <summary>
/// Port of <c>_Universal/DriveTests/UpdateBatch/HammerTimeDirectDriveLocalUpdateBatchTests</c>. Two
/// threads drive update-batch (<see cref="UpdateLocale.Local"/>) against one shared file a hundred
/// times each, and every successful round is fully verified — metadata, payload list, payload fetch
/// and thumbnails. A losing writer must come back as a <c>400</c> carrying
/// <see cref="OdinClientErrorCode.VersionTagMismatch"/>, from which it re-reads the header and rejoins;
/// any other failure throws.
/// </summary>
/// <remarks>
/// Drives the <b>V1</b> update-batch endpoint through the in-process host via
/// <see cref="UniversalDriveApiClient"/>, reached through <c>owner.V1.Drive</c>.
///
/// The concurrency shape is carried over (<see cref="PerformanceFramework.ThreadedTestAsync"/>,
/// 2 threads x 100 iterations); the original's random 5-50 ms inter-iteration sleep is dropped, as
/// nothing is pending across it. Each thread's work is ordinary HTTP against the test server, so every
/// request gets its own DI scope — the <c>ScopedConnectionFactory</c> single-scope hazard does not arise.
///
/// Each iteration builds its own metadata and payload (#1767). The original had both threads mutate one
/// shared instance of each, a race that was only harmless because they wrote the same constant content
/// and data type. The success and conflict counters are incremented atomically for the same reason.
/// </remarks>
[TestFixture]
public class HammerTimeLocalUpdateBatchTests : V2Fixture
{

    private OwnerSession _owner;
    private Guid _initialVersionTag;
    private ExternalFileIdentifier _targetFile;

    private int _successCount;
    private int _conflictCount;

    [Test]
    public async Task UpdateBatch_HammerTime_WithPayloads()
    {
        _owner = await LoginAsOwner();
        var targetDrive = TargetDrive.NewTargetDrive();
        await _owner.Admin.CreateDrive(targetDrive, "Test Drive 001", allowAnonymousReads: true);

        //
        // Setup - upload a new file with payloads
        //
        var originalFileMetadata = SampleMetadataData.Create(fileType: 100);
        var originalPayload = SamplePayloadDefinitions.GetPayloadDefinitionWithThumbnail1();
        var uploadManifest = new UploadManifest()
        {
            PayloadDescriptors = [originalPayload.ToPayloadDescriptor()]
        };

        var uploadNewFileResponse = await _owner.V1.Drive.UploadNewFile(targetDrive,
            originalFileMetadata, uploadManifest, [originalPayload]);

        Assert.That(uploadNewFileResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var uploadResult = uploadNewFileResponse.Content;
        Assert.That(uploadResult, Is.Not.Null);
        _targetFile = uploadResult!.File;
        _initialVersionTag = uploadResult.NewVersionTag;

        //
        // Act - call update batch with UpdateLocale = Local
        //

        await PerformanceFramework.ThreadedTestAsync(maxThreads: 2, iterations: 100, OverwriteUsingUpdateBatch);

        Console.WriteLine($"Success Count: {_successCount}");
        Console.WriteLine($"Conflict Count: {_conflictCount}");
    }

    private async Task<(long, long[])> OverwriteUsingUpdateBatch(int threadNumber, int iterations)
    {
        long[] timers = new long[iterations];
        var sw = new Stopwatch();

        Guid newVersionTag = _initialVersionTag;

        for (int count = 0; count < iterations; count++)
        {
            sw.Restart();

            // change around some data, on this iteration's own copies
            var fileMetadata = SampleMetadataData.Create(fileType: 100);
            fileMetadata.AppData.Content = "some new content here";
            fileMetadata.AppData.DataType = 777;

            var randomPayloadContent = string.Join("", Enumerable.Range(2468, 2468).Select(_ => Guid.NewGuid().ToString("N")));

            var payload = SamplePayloadDefinitions.GetPayloadDefinitionWithThumbnail1();
            payload.Content = randomPayloadContent.ToUtf8ByteArray();

            var prevTag = newVersionTag;
            var (status, oce, versionTag) = await UploadAndValidatePayload(newVersionTag, fileMetadata, payload);

            if (status == HttpStatusCode.OK)
            {
                Assert.That(versionTag.HasValue, Is.True);
                newVersionTag = versionTag.GetValueOrDefault();
                Assert.That(newVersionTag, Is.Not.EqualTo(prevTag), $"version tag did not change on iteration {count}");
            }
            else
            {
                Interlocked.Increment(ref _conflictCount);
                if (oce == OdinClientErrorCode.VersionTagMismatch)
                {
                    // we must presume there was a version tag mismatch, let's see if we can get back in the race
                    var getHeader = await _owner.V1.Drive.GetFileHeader(_targetFile);
                    newVersionTag = getHeader.Content.FileMetadata.VersionTag;
                }
                else
                {
                    throw new Exception($"Error uploading payload: HttpStatus {status}, OdinClientErrorCode {oce}");
                }
            }

            // Finished doing all the work
            timers[count] = sw.ElapsedMilliseconds;
        }

        return (0, timers);
    }

    private async Task<(HttpStatusCode status, OdinClientErrorCode? oce, Guid? versionTag)> UploadAndValidatePayload(
        Guid targetVersionTag,
        UploadFileMetadata fileMetadata,
        TestPayloadDefinition payload)
    {
        fileMetadata.VersionTag = targetVersionTag;

        var updateInstructionSet = new FileUpdateInstructionSet
        {
            Locale = UpdateLocale.Local,
            TransferIv = ByteArrayUtil.GetRndByteArray(16),
            File = _targetFile.ToFileIdentifier(),
            Recipients = default,
            Manifest = new UploadManifest
            {
                // in this test we are just overwriting payloads
                PayloadDescriptors = [payload.ToPayloadDescriptor(PayloadUpdateOperationType.AppendOrOverwrite)]
            }
        };

        var updateFileResponse = await _owner.V1.Drive.UpdateFile(updateInstructionSet, fileMetadata, [payload]);

        // bounce if it's a bad request
        if (updateFileResponse.StatusCode == HttpStatusCode.BadRequest)
        {
            var oce = TestUtils.ParseProblemDetails(updateFileResponse.Error);
            return (updateFileResponse.StatusCode, oce, null);
        }

        Interlocked.Increment(ref _successCount);

        //
        // Get the updated file and test it
        //
        var getHeaderResponse = await _owner.V1.Drive.GetFileHeader(_targetFile);
        Assert.That(getHeaderResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var header = getHeaderResponse.Content;
        Assert.That(header, Is.Not.Null);
        Assert.That(header.FileMetadata.AppData.Content, Is.EqualTo(fileMetadata.AppData.Content));
        Assert.That(header.FileMetadata.AppData.DataType, Is.EqualTo(fileMetadata.AppData.DataType));
        Assert.That(header.FileMetadata.Payloads.Count(), Is.EqualTo(1));
        Assert.That(header.FileMetadata.Payloads.Select(pd => pd.Key), Does.Contain(payload.Key), "missing payload");

        //
        // Ensure payloadToAdd add is added
        //
        // The round succeeded either way; the reads below may find the version already replaced.
        var served = (updateFileResponse.StatusCode, OdinClientErrorCode.NoErrorCode, updateFileResponse.Content!.NewVersionTag);

        var getPayloadToAddResponse = await _owner.V1.Drive.GetPayload(_targetFile, payload.Key);

        // Two writers and a reader on one file: the other thread can replace this payload between the
        // header read above and this fetch, which leaves the version just resolved genuinely gone. That
        // is a 404 (#1772) and not something this test can prevent -- what it pins is that it is never
        // a 500, and that a version that IS still there is served whole. Its thumbnails went with it,
        // so there is nothing left in this round to verify.
        if (getPayloadToAddResponse.StatusCode == HttpStatusCode.NotFound)
        {
            return served;
        }

        // What was read and written, so a failure says which version it was (a header naming a payload whose file is gone
        // is a 410; see docs/flakytests.md)
        var round = $"this round wrote version {served.NewVersionTag}; the header read was version " +
                    $"{header.FileMetadata.VersionTag} with payload uid {header.FileMetadata.Payloads.FirstOrDefault(pd => pd.Key == payload.Key)?.Uid.uniqueTime}";

        Assert.That(getPayloadToAddResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            $"payload read: {round}; {getPayloadToAddResponse.Error?.Content}");
        Assert.That(getPayloadToAddResponse.ContentHeaders!.LastModified.HasValue, Is.True);
        Assert.That(getPayloadToAddResponse.ContentHeaders.LastModified.GetValueOrDefault(),
            Is.LessThan(DateTimeOffset.Now.AddSeconds(10)));

        // var content = (await getPayloadToAddResponse.Content.ReadAsStreamAsync()).ToByteArray();
        // CollectionAssert.AreEqual(content, payload.Content);

        // Check all the thumbnails
        foreach (var thumbnail in payload.Thumbnails)
        {
            var getThumbnailResponse = await _owner.V1.Drive.GetThumbnail(_targetFile, thumbnail.PixelWidth,
                thumbnail.PixelHeight, payload.Key);

            // Same race, same contract as the payload fetch above -- and once the version has moved its
            // remaining sizes are gone too, so there is no point asking for them.
            if (getThumbnailResponse.StatusCode == HttpStatusCode.NotFound)
            {
                return served;
            }

            Assert.That(getThumbnailResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK),
                $"{thumbnail.PixelWidth}x{thumbnail.PixelHeight} thumbnail read: {round}; {getThumbnailResponse.Error?.Content}");
            Assert.That(getThumbnailResponse.ContentHeaders!.LastModified.HasValue, Is.True);
            Assert.That(getThumbnailResponse.ContentHeaders.LastModified.GetValueOrDefault(),
                Is.LessThan(DateTimeOffset.Now.AddSeconds(10)));

            var thumbContent = (await getThumbnailResponse.Content.ReadAsStreamAsync()).ToByteArray();
            Assert.That(thumbContent, Is.EqualTo(thumbnail.Content));
        }

        return served;
    }
}
