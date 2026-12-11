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
using Odin.Core.Storage.Database.Identity.Table;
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
using Odin.Services.Drives.FileSystem.Base.Upload.Attachments;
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
    public async Task DeletingAPayloadOverAStaleHeaderReadsTheCurrentOneAndKeepsTheEditSinceIt()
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
        var deletedPath = await StoredPayloadPathAsync(owner, drive, file.FileId, payloads[1].Key);

        // A caller really behind the edit is refused, though the stale header the server reads is at its tag
        await ForgetCachedHeaderRowsAsync(owner);
        await ServeStaleHeaderRowAsync(owner, beforeTheEdit);
        var behind = await owner.V1.Drive.DeletePayload(file, upload.Content.NewVersionTag, payloads[1].Key);
        Assert.That((behind.StatusCode, TestUtils.ParseProblemDetails(behind.Error!)),
            Is.EqualTo((HttpStatusCode.BadRequest, OdinClientErrorCode.VersionTagMismatch)), $"a caller behind: {behind.Error?.Content}");

        // A caller at the current version deletes, built on the header as it is now
        await ForgetCachedHeaderRowsAsync(owner);
        await ServeStaleHeaderRowAsync(owner, beforeTheEdit);
        var delete = await owner.V1.Drive.DeletePayload(file, edit.Content!.NewVersionTag, payloads[1].Key);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"a caller at the current version: {delete.Error?.Content}");

        await ForgetCachedHeaderRowsAsync(owner);
        var header = (await owner.V1.Drive.GetFileHeader(file)).Content!;
        Assert.That((header.FileMetadata.AppData.Content, string.Join(",", header.FileMetadata.Payloads.Select(p => p.Key))),
            Is.EqualTo(("the edit", payloads[0].Key)), "the edit stands, less the deleted payload");
        Assert.That(File.Exists(deletedPath), Is.False, $"the deleted payload's file is gone: {deletedPath}");
    }

    /// <summary>
    /// A metadata-only overwrite keeps the payloads of the header it read: over a stale one it named a payload replaced and
    /// deleted since.
    /// </summary>
    [Test]
    public async Task OverwritingMetadataOverAStaleHeaderKeepsThePayloadReplacedSince()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "stale header metadata overwrite", allowAnonymousReads: false);
        var (file, beforeTheReplace, payload, replaced) = await UploadAndReplaceThePayloadAsync(owner, drive);
        var replacedTag = replaced.Content!.NewVersionTag;
        var currentPath = await StoredPayloadPathAsync(owner, drive, file.FileId, payload.Key);

        await ForgetCachedHeaderRowsAsync(owner);
        await ServeStaleHeaderRowAsync(owner, beforeTheReplace);
        var overwrite = await owner.V1.Drive.UpdateExistingMetadata(file, replacedTag, OwnerOnlyMetadata("overwritten"));
        Assert.That(overwrite.StatusCode, Is.EqualTo(HttpStatusCode.OK), overwrite.Error?.Content);

        await ForgetCachedHeaderRowsAsync(owner);
        Assert.That(await StoredPayloadPathAsync(owner, drive, file.FileId, payload.Key), Is.EqualTo(currentPath),
            "the header names the payload as it was replaced, not the deleted one before it");
        var read = await owner.V1.Drive.GetPayload(file, payload.Key);
        var content = read.IsSuccessStatusCode ? await read.Content!.ReadAsStringAsync() : read.Error?.Content;
        Assert.That((read.StatusCode, content), Is.EqualTo((HttpStatusCode.OK, payload.Content.ToStringFromUtf8Bytes())),
            "the payload reads back");
    }

    /// <summary>
    /// A full overwrite deletes the payloads of the header it read: over a stale one it deleted a payload already gone,
    /// and orphaned the current one.
    /// </summary>
    [Test]
    public async Task OverwritingAFileOverAStaleHeaderDeletesTheCurrentPayloads()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "stale header file overwrite", allowAnonymousReads: false);
        var (file, beforeTheReplace, payload, replaced) = await UploadAndReplaceThePayloadAsync(owner, drive);
        var currentPath = await StoredPayloadPathAsync(owner, drive, file.FileId, payload.Key);

        await ForgetCachedHeaderRowsAsync(owner);
        await ServeStaleHeaderRowAsync(owner, beforeTheReplace);
        var overwriting = SamplePayloadDefinitions.GetPayloadDefinition2();
        var overwrite = await owner.V1.Drive.UploadNewFile(drive, OwnerOnlyMetadata("overwritten", replaced.Content!.NewVersionTag),
            new UploadManifest { PayloadDescriptors = [overwriting.ToPayloadDescriptor()] }, [overwriting],
            overwriteFileId: file.FileId);
        Assert.That(overwrite.StatusCode, Is.EqualTo(HttpStatusCode.OK), overwrite.Error?.Content);

        await ForgetCachedHeaderRowsAsync(owner);
        var header = (await owner.V1.Drive.GetFileHeader(file)).Content!;
        Assert.That(string.Join(",", header.FileMetadata.Payloads.Select(p => p.Key)), Is.EqualTo(overwriting.Key),
            "the overwrite's payloads are the file's");
        Assert.That(File.Exists(currentPath), Is.False, $"the payload the overwrite replaced is deleted: {currentPath}");
    }

    /// <summary>
    /// A file whose one payload was replaced: the file, its header row before the replace, the payload as replaced, and
    /// the replace's response
    /// </summary>
    private async Task<(ExternalFileIdentifier file, DriveMainIndexRecord beforeTheReplace, TestPayloadDefinition payload,
        ApiResponse<UploadPayloadResult> replaced)> UploadAndReplaceThePayloadAsync(OwnerSession owner, TargetDrive drive)
    {
        var payload = SamplePayloadDefinitions.GetPayloadDefinition1();
        var upload = await owner.V1.Drive.UploadNewFile(drive, OwnerOnlyMetadata("before the replace"),
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload]);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var file = upload.Content!.File;
        var beforeTheReplace = await HeaderRowAsync(owner, drive.Alias, file.FileId);
        var replacedPath = await StoredPayloadPathAsync(owner, drive, file.FileId, payload.Key);

        payload.Content = "the payload as replaced".ToUtf8ByteArray();
        var replaced = await owner.V1.Drive.UploadPayloads(file, upload.Content.NewVersionTag,
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload]);
        Assert.That(replaced.StatusCode, Is.EqualTo(HttpStatusCode.OK), replaced.Error?.Content);
        Assert.That(File.Exists(replacedPath), Is.False, $"precondition: the replaced payload is deleted: {replacedPath}");
        return (file, beforeTheReplace, payload, replaced);
    }

    private static UploadFileMetadata OwnerOnlyMetadata(string content, Guid? versionTag = null) => new()
    {
        IsEncrypted = false,
        VersionTag = versionTag,
        AppData = new UploadAppFileMetaData { Content = content, FileType = 101 },
        AccessControlList = AccessControlList.OwnerOnly
    };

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
