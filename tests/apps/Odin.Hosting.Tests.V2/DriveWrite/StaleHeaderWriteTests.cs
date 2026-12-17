#nullable enable
using System;
using Autofac;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Storage;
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
/// A write that rebuilds a file's header builds on the version the caller names, though the server's cached header is stale
/// (<see cref="V2Fixture.ServeStaleHeaderRowAsync"/>); a caller behind that version is refused.
/// </summary>
[TestFixture]
public class StaleHeaderWriteTests : V2Fixture
{
    /// <summary>A payload delete over a stale cached header deletes from the current header; a caller behind gets 4160.</summary>
    [Test]
    public async Task DeletingAPayloadOverAStaleHeaderReadsTheCurrentOneAndKeepsTheEditSinceIt()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "stale header", allowAnonymousReads: false);

        List<TestPayloadDefinition> payloads =
            [SamplePayloadDefinitions.GetPayloadDefinition1(), SamplePayloadDefinitions.GetPayloadDefinition2()];
        var (file, uploaded, beforeTheEdit, edited) = await UploadThenEditAsync(owner, drive, payloads);
        var deletedPath = await StoredPayloadPathAsync(owner, drive, file.FileId, payloads[1].Key);

        // A caller really behind the edit is refused, though the stale header the server reads is at its tag
        await ServeStaleHeaderRowAsync(owner, beforeTheEdit);
        var behind = await owner.V1.Drive.DeletePayload(file, uploaded, payloads[1].Key);
        Assert.That((behind.StatusCode, TestUtils.ParseProblemDetails(behind.Error!)),
            Is.EqualTo((HttpStatusCode.BadRequest, OdinClientErrorCode.VersionTagMismatch)), $"a caller behind: {behind.Error?.Content}");

        // A caller at the current version deletes, built on the header as it is now
        await ServeStaleHeaderRowAsync(owner, beforeTheEdit);
        var delete = await owner.V1.Drive.DeletePayload(file, edited, payloads[1].Key);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"a caller at the current version: {delete.Error?.Content}");

        await ForgetCachedHeaderRowsAsync(owner);
        var header = (await owner.V1.Drive.GetFileHeader(file)).Content!;
        Assert.That((header.FileMetadata.AppData.Content, string.Join(",", header.FileMetadata.Payloads.Select(p => p.Key))),
            Is.EqualTo(("the edit", payloads[0].Key)), "the edit stands, less the deleted payload");
        Assert.That(File.Exists(deletedPath), Is.False, $"the deleted payload's file is gone: {deletedPath}");
    }

    /// <summary>
    /// A write refused with 4160 after reading past a stale cached header drops it: the next read gets the current header,
    /// not the stale one, though nothing was written.
    /// </summary>
    [Test]
    public async Task ARefusedWriteOverAStaleHeaderDropsIt()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "stale header", allowAnonymousReads: false);

        var payload = SamplePayloadDefinitions.GetPayloadDefinition1();
        var (file, _, beforeTheEdit, edited) = await UploadThenEditAsync(owner, drive, [payload]);

        // A tag neither the stale header nor the stored one has: read past the cache, then refused
        await ServeStaleHeaderRowAsync(owner, beforeTheEdit);
        var refused = await owner.V1.Drive.DeletePayload(file, Guid.NewGuid(), payload.Key);
        Assert.That((refused.StatusCode, TestUtils.ParseProblemDetails(refused.Error!)),
            Is.EqualTo((HttpStatusCode.BadRequest, OdinClientErrorCode.VersionTagMismatch)), $"an unknown tag: {refused.Error?.Content}");

        var header = (await owner.V1.Drive.GetFileHeader(file)).Content!;
        Assert.That((header.FileMetadata.AppData.Content, header.FileMetadata.VersionTag),
            Is.EqualTo(("the edit", edited)), "the read after the refused write");
    }

    /// <summary>A payload delete over a stale cached header from before the payload was added deletes it.</summary>
    [Test]
    public async Task DeletingAPayloadAddedSinceTheStaleHeaderDeletesIt()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "stale header added payload", allowAnonymousReads: false);

        var kept = SamplePayloadDefinitions.GetPayloadDefinition1();
        var added = SamplePayloadDefinitions.GetPayloadDefinition2();
        var upload = await owner.V1.Drive.UploadNewFile(drive, OwnerOnlyMetadata("one payload"),
            new UploadManifest { PayloadDescriptors = [kept.ToPayloadDescriptor()] }, [kept]);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var file = upload.Content!.File;
        var beforeTheAdd = await HeaderRowAsync(owner, drive.Alias, file.FileId);

        var add = await owner.V1.Drive.UploadPayloads(file, upload.Content.NewVersionTag,
            new UploadManifest { PayloadDescriptors = [added.ToPayloadDescriptor()] }, [added]);
        Assert.That(add.StatusCode, Is.EqualTo(HttpStatusCode.OK), add.Error?.Content);
        var addedPath = await StoredPayloadPathAsync(owner, drive, file.FileId, added.Key);

        await ServeStaleHeaderRowAsync(owner, beforeTheAdd);
        var delete = await owner.V1.Drive.DeletePayload(file, add.Content!.NewVersionTag, added.Key);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);

        await ForgetCachedHeaderRowsAsync(owner);
        var header = (await owner.V1.Drive.GetFileHeader(file)).Content!;
        Assert.That(string.Join(",", header.FileMetadata.Payloads.Select(p => p.Key)), Is.EqualTo(kept.Key),
            "the added payload is no longer listed");
        Assert.That(File.Exists(addedPath), Is.False, $"the added payload's file is deleted: {addedPath}");
    }

    /// <summary>
    /// A write over a cached "no such file" for a file that exists builds on the stored header, asked of the service
    /// (<see cref="WritesThroughTheRoutesOverACachedMissingFileLand"/> asks the routes).
    /// </summary>
    [Test]
    public async Task AWriteOverACachedMissingFileReadsTheStoredOne()
    {
        var owner = await LoginAsOwner();
        var (drive, upload) = await UploadAFileAsync(owner);
        var file = upload.File;

        await ServeStaleHeaderRowAsync(owner, drive.Alias, file.FileId, staleRow: null);
        var (scope, context) = await MigrationContextAsync(owner);
        await using var requestScope = scope.BeginLifetimeScope();
        var fs = requestScope.Resolve<FileSystemResolver>().ResolveFileSystem(FileSystemType.Standard);
        Assert.That(async () => await fs.Storage.UpdateArchivalStatus(new InternalDriveFileId(drive.Alias, file.FileId),
            upload.NewVersionTag, archivalStatus: 1, context), Throws.Nothing, "a write at the file's version tag");

        await ForgetCachedHeaderRowsAsync(owner);
        var header = (await owner.V1.Drive.GetFileHeader(file)).Content!;
        Assert.That(header.FileMetadata.AppData.ArchivalStatus, Is.EqualTo(1), "the write stands");
    }

    /// <summary>
    /// #2323: the routes that check a file exists before a write confirm a cached "no such file" against the database:
    /// a metadata overwrite and a payload upload over one land (they answered 4101).
    /// </summary>
    [Test]
    public async Task WritesThroughTheRoutesOverACachedMissingFileLand()
    {
        var owner = await LoginAsOwner();
        var (drive, upload) = await UploadAFileAsync(owner);
        var file = upload.File;

        await ServeStaleHeaderRowAsync(owner, drive.Alias, file.FileId, staleRow: null);
        var overwrite = await owner.V1.Drive.UpdateExistingMetadata(file, upload.NewVersionTag, OwnerOnlyMetadata("after"));
        Assert.That(overwrite.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"a metadata overwrite: {overwrite.Error?.Content}");

        await ServeStaleHeaderRowAsync(owner, drive.Alias, file.FileId, staleRow: null);
        var payload = SamplePayloadDefinitions.GetPayloadDefinition1();
        var payloadUpload = await owner.V1.Drive.UploadPayloads(file, overwrite.Content!.NewVersionTag,
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload]);
        Assert.That(payloadUpload.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"a payload upload: {payloadUpload.Error?.Content}");
    }

    /// <summary>
    /// #2323: resolving a file's file system over a cached "no such file" finds it (the V2 update's first step, which
    /// answered 500), and drops the miss, so a cached read after it, with no write in between, finds the file.
    /// </summary>
    [Test]
    public async Task ResolvingAFileOverACachedMissFindsItAndDropsTheMiss()
    {
        var owner = await LoginAsOwner();
        var (drive, upload) = await UploadAFileAsync(owner);
        var file = new InternalDriveFileId(drive.Alias, upload.File.FileId);

        await ServeStaleHeaderRowAsync(owner, drive.Alias, file.FileId, staleRow: null);
        var (scope, context) = await MigrationContextAsync(owner);
        await using var requestScope = scope.BeginLifetimeScope();
        var fs = await requestScope.Resolve<FileSystemResolver>().ResolveFileSystem(file, context);
        Assert.That(fs.Storage.GetFileSystemType(), Is.EqualTo(FileSystemType.Standard), "the file's file system");

        var cached = await requestScope.Resolve<TableDriveMainIndexCached>().GetAsync(file.DriveId, file.FileId);
        Assert.That(cached?.fileId, Is.EqualTo(file.FileId), "the cached read after, with no write in between");
    }

    /// <summary>
    /// #2323: writes that read the header for writing confirm a cached "no such file": local tags and a soft delete over
    /// one land (they answered "not found").
    /// </summary>
    [Test]
    public async Task LocalTagsAndASoftDeleteOverACachedMissingFileLand()
    {
        var owner = await LoginAsOwner();
        var (drive, upload) = await UploadAFileAsync(owner);
        var file = upload.File;

        await ServeStaleHeaderRowAsync(owner, drive.Alias, file.FileId, staleRow: null);
        var tags = await owner.V1.Drive.UpdateLocalAppMetadataTags(new UpdateLocalMetadataTagsRequest
        {
            File = file, LocalVersionTag = Guid.Empty, Tags = [Guid.NewGuid()]
        });
        Assert.That(tags.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"local tags: {tags.Error?.Content}");

        await ServeStaleHeaderRowAsync(owner, drive.Alias, file.FileId, staleRow: null);
        var delete = await owner.V1.Drive.SoftDeleteFile(file);
        Assert.That((delete.StatusCode, delete.Content?.LocalFileNotFound), Is.EqualTo((HttpStatusCode.OK, false)),
            $"a soft delete: {delete.Error?.Content}");
    }

    /// <summary>#2323: a hard delete without a version over a cached "no such file" deletes the file (it skipped it).</summary>
    [Test]
    public async Task AnUntaggedHardDeleteOverACachedMissingFileDeletesIt()
    {
        var owner = await LoginAsOwner();
        var (drive, upload) = await UploadAFileAsync(owner);
        var file = new InternalDriveFileId(drive.Alias, upload.File.FileId);

        await ServeStaleHeaderRowAsync(owner, drive.Alias, file.FileId, staleRow: null);
        var (scope, context) = await MigrationContextAsync(owner);
        await using (var requestScope = scope.BeginLifetimeScope())
        {
            var fs = requestScope.Resolve<FileSystemResolver>().ResolveFileSystem(FileSystemType.Standard);
            await fs.Storage.HardDeleteLongTermFile(file, context);
        }

        await ForgetCachedHeaderRowsAsync(owner);
        var read = await owner.V1.Drive.GetFileHeader(upload.File);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "the file after the delete");
    }

    /// <summary>A metadata-only overwrite over a stale cached header keeps the current header's payloads.</summary>
    [Test]
    public async Task OverwritingMetadataOverAStaleHeaderKeepsThePayloadReplacedSince()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "stale header metadata overwrite", allowAnonymousReads: false);
        var (file, beforeTheReplace, payload, replaced) = await UploadAndReplaceThePayloadAsync(owner, drive);
        var replacedTag = replaced.Content!.NewVersionTag;
        var currentPath = await StoredPayloadPathAsync(owner, drive, file.FileId, payload.Key);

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

    /// <summary>A full overwrite over a stale cached header deletes the current header's payloads.</summary>
    [Test]
    public async Task OverwritingAFileOverAStaleHeaderDeletesTheCurrentPayloads()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "stale header file overwrite", allowAnonymousReads: false);
        var (file, beforeTheReplace, payload, replaced) = await UploadAndReplaceThePayloadAsync(owner, drive);
        var currentPath = await StoredPayloadPathAsync(owner, drive, file.FileId, payload.Key);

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

    /// <summary>A file with no payload, on a drive of its own</summary>
    private static async Task<(TargetDrive drive, UploadResult upload)> UploadAFileAsync(OwnerSession owner)
    {
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "stale header cached missing", allowAnonymousReads: false);
        var upload = await owner.V1.Drive.UploadNewMetadata(drive, OwnerOnlyMetadata("before"));
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        return (drive, upload.Content!);
    }

    /// <summary>
    /// A file with <paramref name="payloads"/>, then an edit to its content that keeps them: its version tags before and
    /// after the edit, and its header row before it
    /// </summary>
    private async Task<(ExternalFileIdentifier file, Guid uploaded, DriveMainIndexRecord beforeTheEdit, Guid edited)> UploadThenEditAsync(
        OwnerSession owner, TargetDrive drive, List<TestPayloadDefinition> payloads)
    {
        var upload = await owner.V1.Drive.UploadNewFile(drive, OwnerOnlyMetadata("before the edit"),
            new UploadManifest { PayloadDescriptors = payloads.ToPayloadDescriptorList().ToList() }, payloads);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var file = upload.Content!.File;
        var beforeTheEdit = await HeaderRowAsync(owner, drive.Alias, file.FileId);

        var edit = await owner.V1.Drive.UpdateExistingMetadata(file, upload.Content.NewVersionTag, OwnerOnlyMetadata("the edit"));
        Assert.That(edit.StatusCode, Is.EqualTo(HttpStatusCode.OK), edit.Error?.Content);
        return (file, upload.Content.NewVersionTag, beforeTheEdit, edit.Content!.NewVersionTag);
    }

    /// <summary>A file whose one payload was replaced, its header row before the replace, the payload and the replace's response</summary>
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

    /// <summary>An update-batch over a stale cached header builds on the current header, keeping the edit made since.</summary>
    [Test]
    public async Task AnUpdateBatchOverAStaleHeaderBuildsOnTheCurrentOneAndKeepsTheEditSinceIt()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "stale header update batch", allowAnonymousReads: false);

        var first = SamplePayloadDefinitions.GetPayloadDefinition1();
        var second = SamplePayloadDefinitions.GetPayloadDefinition2();
        var upload = await owner.Drives.Writer.CreateNewUnencryptedFile(drive.Alias, OwnerOnlyMetadata("before the edit"),
            new UploadManifest { PayloadDescriptors = [first.ToPayloadDescriptor(), second.ToPayloadDescriptor()] }, [first, second]);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var fileId = upload.Content!.FileId;
        var beforeTheEdit = await HeaderRowAsync(owner, drive.Alias, fileId);

        // An edit since: the second payload is replaced, and its first version deleted
        second.Content = "the edit's second payload".ToUtf8ByteArray();
        var edit = await UpdatePayloadAsync(owner, drive, fileId, upload.Content.NewVersionTag, second);
        Assert.That(edit.StatusCode, Is.EqualTo(HttpStatusCode.OK), edit.Error?.Content);
        var editedSecondPath = await StoredPayloadPathAsync(owner, drive, fileId, second.Key);

        // The caller knows the current version; the server reads the header as it was before the edit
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
        return owner.Drives.Writer.UpdateFileByFileId(drive.Alias, fileId, new FileUpdateInstructionSetV2
        {
            Locale = UpdateLocale.Local,
            TransferIv = ByteArrayUtil.GetRndByteArray(16),
            Manifest = new UploadManifest
            {
                PayloadDescriptors = [payload.ToPayloadDescriptor(PayloadUpdateOperationType.AppendOrOverwrite)]
            }
        }, OwnerOnlyMetadata("after the edit", versionTag), [payload]);
    }
}
