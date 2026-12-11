#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Authorization.Acl;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Refit;

namespace Odin.Hosting.Tests.V2.DriveWrite;

/// <summary>
/// A write that rebuilds a file's header from the one it read must not save it over a later version: the write is
/// conditional only on the caller's version tag, so a header read stale (a lost cache invalidation, #2093) would pass that
/// check and undo whatever changed since.  The server is made to read a stale header (<see cref="V2Fixture.ServeStaleHeaderRowAsync"/>).
/// </summary>
[TestFixture]
public class StaleHeaderWriteTests : V2Fixture
{
    [Test]
    public async Task DeletingAPayloadOverAStaleHeaderIsRefusedAndKeepsTheEditSinceIt()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "stale header", allowAnonymousReads: false);

        List<TestPayloadDefinition> payloads =
            [SamplePayloadDefinitions.GetPayloadDefinition1(), SamplePayloadDefinitions.GetPayloadDefinition2()];
        var metadata = new UploadFileMetadata
        {
            IsEncrypted = false,
            AppData = new UploadAppFileMetaData { Content = "before the edit", FileType = 101 },
            AccessControlList = AccessControlList.OwnerOnly
        };
        var upload = await owner.V1.Drive.UploadNewFile(drive, metadata,
            new UploadManifest { PayloadDescriptors = payloads.ToPayloadDescriptorList().ToList() }, payloads);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var file = upload.Content!.File;
        var beforeTheEdit = await HeaderRowAsync(owner, drive.Alias, file.FileId);

        // An edit since: the content changes, the payloads stay
        metadata.AppData.Content = "the edit";
        var edit = await owner.V1.Drive.UpdateExistingMetadata(file, upload.Content.NewVersionTag, metadata);
        Assert.That(edit.StatusCode, Is.EqualTo(HttpStatusCode.OK), edit.Error?.Content);

        // The caller knows the current version; the server reads the header as it was before the edit
        await ServeStaleHeaderRowAsync(owner, beforeTheEdit);
        var delete = await owner.V1.Drive.DeletePayload(file, edit.Content!.NewVersionTag, payloads[1].Key);

        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a delete built on a header at another version");
        Assert.That(TestUtils.ParseProblemDetails(delete.Error!), Is.EqualTo(OdinClientErrorCode.VersionTagMismatch));

        await ForgetCachedHeaderRowsAsync(owner);
        var header = (await owner.V1.Drive.GetFileHeader(file)).Content!;
        Assert.That((header.FileMetadata.AppData.Content, header.FileMetadata.VersionTag),
            Is.EqualTo(("the edit", edit.Content.NewVersionTag)), "the edit stands");
        Assert.That(header.FileMetadata.Payloads.Select(p => p.Key), Is.EquivalentTo(payloads.Select(p => p.Key)),
            "both payloads are still listed");
    }

    /// <summary>
    /// An update-batch builds the header it writes, and the payloads it deletes, from the header it read.  Read stale, it
    /// used to pass the write's check on the caller's (current) tag: the header written named the payload the edit since
    /// had replaced and deleted, and the edit's payload was orphaned.  When the stale header's own payload had been
    /// replaced too, it was deleted a second time ("source payload does not exist", HammerTimeLocalUpdateBatchTests in
    /// docs/flakytests.md).  A cached read behind the caller's tag is now read again past the cache.
    /// </summary>
    [Test]
    public async Task AnUpdateBatchOverAStaleHeaderBuildsOnTheCurrentOneAndKeepsTheEditSinceIt()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "stale header update batch", allowAnonymousReads: false);

        var first = SamplePayloadDefinitions.GetPayloadDefinition1();
        var second = SamplePayloadDefinitions.GetPayloadDefinition2();
        var metadata = new UploadFileMetadata
        {
            IsEncrypted = false,
            AppData = new UploadAppFileMetaData { Content = "before the edit", FileType = 101 },
            AccessControlList = AccessControlList.OwnerOnly
        };
        var upload = await owner.Drives.Writer.CreateNewUnencryptedFile(drive.Alias, metadata,
            new UploadManifest { PayloadDescriptors = [first.ToPayloadDescriptor(), second.ToPayloadDescriptor()] }, [first, second]);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var fileId = upload.Content!.FileId;
        var beforeTheEdit = await HeaderRowAsync(owner, drive.Alias, fileId);

        // An edit since: the second payload is replaced, and its first version deleted
        second.Content = "the edit's second payload".ToUtf8ByteArray();
        var edit = await UpdatePayloadAsync(owner, drive, fileId, upload.Content.NewVersionTag, second);
        Assert.That(edit.StatusCode, Is.EqualTo(HttpStatusCode.OK), edit.Error?.Content);
        var editedSecondPath = await StoredPayloadPathAsync(owner, drive, fileId, second.Key);

        // The caller knows the current version; the server reads the header as it was before the edit (the read of the
        // path above cached the current one)
        await ForgetCachedHeaderRowsAsync(owner);
        await ServeStaleHeaderRowAsync(owner, beforeTheEdit);
        var replacedFirstPath = await StoredPayloadPathAsync(owner, drive, fileId, first.Key);
        first.Content = "the stale round's first payload".ToUtf8ByteArray();
        var update = await UpdatePayloadAsync(owner, drive, fileId, edit.Content!.NewVersionTag, first);
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);

        await ForgetCachedHeaderRowsAsync(owner);
        var read = await owner.Drives.Reader.GetFileHeaderAsync(drive.Alias, fileId);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), read.Error?.Content);
        var header = read.Content!;
        Assert.That(header.FileMetadata.VersionTag, Is.EqualTo(update.Content!.NewVersionTag), "the update is the current version");
        Assert.That(await StoredPayloadPathAsync(owner, drive, fileId, second.Key), Is.EqualTo(editedSecondPath),
            "the header names the edit's second payload, not the one the edit replaced");

        foreach (var (payload, what) in new[] { (first, "the update's first payload"), (second, "the edit's second payload") })
        {
            var payloadRead = await owner.Drives.Reader.GetPayloadAsync(drive.Alias, fileId, payload.Key);
            var content = payloadRead.IsSuccessStatusCode ? await payloadRead.Content!.ReadAsStringAsync() : payloadRead.Error?.Content;
            Assert.That((payloadRead.StatusCode, content), Is.EqualTo((HttpStatusCode.OK, payload.Content.ToStringFromUtf8Bytes())),
                $"{what} reads back");
        }

        Assert.That(File.Exists(replacedFirstPath), Is.False, $"the first payload the update replaced is deleted: {replacedFirstPath}");
    }

    private static Task<ApiResponse<UpdateFileResult>> UpdatePayloadAsync(OwnerSession owner, TargetDrive drive, Guid fileId,
        Guid versionTag, TestPayloadDefinition payload)
    {
        var metadata = new UploadFileMetadata
        {
            IsEncrypted = false,
            VersionTag = versionTag,
            AppData = new UploadAppFileMetaData { Content = "after the edit", FileType = 101 },
            AccessControlList = AccessControlList.OwnerOnly
        };
        return owner.Drives.Writer.UpdateFileByFileId(drive.Alias, fileId, new FileUpdateInstructionSetV2
        {
            Locale = UpdateLocale.Local,
            TransferIv = ByteArrayUtil.GetRndByteArray(16),
            Manifest = new UploadManifest
            {
                PayloadDescriptors = [payload.ToPayloadDescriptor(PayloadUpdateOperationType.AppendOrOverwrite)]
            }
        }, metadata, [payload]);
    }
}
