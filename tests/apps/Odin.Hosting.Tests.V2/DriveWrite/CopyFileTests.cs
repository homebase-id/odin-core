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
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive;
using Refit;

namespace Odin.Hosting.Tests.V2.DriveWrite;

/// <summary>
/// A new file whose payloads are copied on the server from another file of the owner's (<c>files/copy</c>), so a client
/// needn't download them to upload them again.
/// </summary>
[TestFixture]
public class CopyFileTests : V2Fixture
{
    private const string CopyKey = "photo_main";

    protected override string[] HostIdentities => [Identities.Frodo];

    [Test]
    public async Task ACopyHasTheSourcesBytesAndThumbnailsAndOutlivesIt()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var source = await UploadSource(owner, await ZkTestFiles.CreateServerShareDriveAsync(owner));
        var target = await ZkTestFiles.CreateServerShareDriveAsync(owner);

        var copy = await Copy(owner, target, source);

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.OK), copy.Error?.Content);
        await AssertIsCopy(owner, target, copy.Content!.FileId, source);

        var delete = await owner.Drives.Writer.SoftDeleteFile(source.Drive.Alias, source.FileId);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        await AssertIsCopy(owner, target, copy.Content.FileId, source);
    }

    [Test]
    public async Task ACopyOntoAZeroKnowledgeDriveKeepsItsFileKeyFromTheServer()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var (_, _, driveKey) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(owner, OwnerLogin.DefaultPassword);
        var source = await UploadSource(owner, await ZkTestFiles.CreateServerShareDriveAsync(owner));

        var fileKey = ZkTestFiles.WithNewIv(source.FileKey);
        var copy = await Copy(owner, ZkTestFiles.Drive, source, fileKey, ZkBrowser.LockFileKey(fileKey, driveKey));

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.OK), copy.Error?.Content);
        await AssertIsCopy(owner, ZkTestFiles.Drive, copy.Content!.FileId, source);
    }

    [Test]
    public async Task AFileTheServerCantOpenIsCopiedOnlyToAZeroKnowledgeDrive()
    {
        // The copy has the source's file key, and a Server Share drive's the server opens
        var owner = await LoginAsOwner(Identities.Frodo);
        var (_, _, driveKey) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(owner, OwnerLogin.DefaultPassword);
        var source = await UploadSource(owner, ZkTestFiles.Drive, driveKey: driveKey);

        var serverShare = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        AssertRefused(await Copy(owner, serverShare, source), OdinClientErrorCode.InvalidUpload);

        var fileKey = ZkTestFiles.WithNewIv(source.FileKey);
        var copy = await Copy(owner, ZkTestFiles.Drive, source, fileKey, ZkBrowser.LockFileKey(fileKey, driveKey));
        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.OK), copy.Error?.Content);
        await AssertIsCopy(owner, ZkTestFiles.Drive, copy.Content!.FileId, source);
    }

    [Test]
    public async Task ACopyRefusedAsItsFileIsMadeLeavesNothingStored()
    {
        // With only Write the app holds no storage key to lock the new file's key header with
        var owner = await LoginAsOwner(Identities.Frodo);
        var readable = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var writable = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var source = await UploadSource(owner, readable);
        var app = await AppSession.SetupAsync(owner, new PermissionSetGrantRequest
        {
            Drives =
            [
                new DriveGrantRequest { PermissionedDrive = new PermissionedDrive { Drive = readable, Permission = DrivePermission.Read } },
                new DriveGrantRequest { PermissionedDrive = new PermissionedDrive { Drive = writable, Permission = DrivePermission.Write } }
            ],
            PermissionSet = new PermissionSet()
        });

        var copy = await Copy(app, writable, source);

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        await AssertNoPayloadFilesAsync(owner, writable);
    }

    [Test]
    public async Task ACopySaysWhatItsDescriptorSaysAndOtherwiseWhatTheSourcesDid()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var source = await UploadSource(owner, await ZkTestFiles.CreateServerShareDriveAsync(owner));
        var target = await ZkTestFiles.CreateServerShareDriveAsync(owner);

        var payloads = CopyOf(source);
        payloads.Single().DescriptorContent = "the copy's own";
        var copy = await Copy(owner, target, source, payloads: payloads);

        var header = await owner.Drives.Reader.GetFileHeaderAsync(target.Alias, copy.Content!.FileId);
        var payload = header.Content!.FileMetadata.Payloads.Single();
        Assert.That(payload.Key, Is.EqualTo(CopyKey));
        Assert.That(payload.DescriptorContent, Is.EqualTo("the copy's own"));
        Assert.That(payload.ContentType, Is.EqualTo(source.Payload.ContentType));
        Assert.That(payload.PreviewThumbnail.Content, Is.EqualTo(source.Payload.PreviewThumbnail.Content));
        Assert.That(payload.Iv, Is.EqualTo(source.Payload.Iv));
    }

    [Test]
    public async Task AnAppCopiesOnlyFromADriveItMayRead()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var ownSource = await UploadSource(owner, drive);
        var otherSource = await UploadSource(owner, await ZkTestFiles.CreateServerShareDriveAsync(owner));
        var app = await AppSession.SetupAsync(owner, drive, DrivePermission.ReadWrite);

        var allowed = await Copy(app, drive, ownSource);
        Assert.That(allowed.StatusCode, Is.EqualTo(HttpStatusCode.OK), allowed.Error?.Content);

        var refused = await Copy(app, drive, otherSource);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task AnAppThatMayOnlyWriteCopiesNothing()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var source = await UploadSource(owner, drive);
        var app = await AppSession.SetupAsync(owner, drive, DrivePermission.Write);

        var copy = await Copy(app, drive, source);

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task AGuestCopiesNothing()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var payload = SamplePayloadDefinitions.GetPayloadDefinition1();
        var metadata = Metadata();
        metadata.AccessControlList = AccessControlList.Authenticated;
        var upload = await owner.Drives.Writer.CreateNewUnencryptedFile(drive.Alias, metadata,
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload]);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var source = new Source(drive, upload.Content!.FileId, KeyHeader.Empty(), payload);
        var guest = await GuestSession.SetupAsync(owner, drive, DrivePermission.ReadWrite);
        var read = await guest.Drives.Reader.GetPayloadAsync(drive.Alias, source.FileId, payload.Key);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), "precondition: the guest may read what it may not copy");

        var copy = await guest.Drives.Writer.CopyFile(drive.Alias, Metadata(), SourceOf(source), CopyOf(source));

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task AFileThatExpiresIsNotCopied()
    {
        // A view-once photo's copy would outlive it
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var source = await UploadSource(owner, drive, ttl: FileTtl.AfterFirstRead(TimeSpan.FromDays(1)));

        AssertRefused(await Copy(owner, drive, source), OdinClientErrorCode.InvalidUpload);
    }

    [Test]
    public async Task AnEncryptedPayloadIsNotCopiedToAnUnencryptedFile()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var source = await UploadSource(owner, drive);

        var copy = await owner.Drives.Writer.CopyFile(drive.Alias, Metadata(), SourceOf(source), CopyOf(source));

        AssertRefused(copy, OdinClientErrorCode.InvalidUpload);
    }

    [Test]
    public async Task APayloadThatIsNotThereIsRefused()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var source = await UploadSource(owner, drive);
        var payloads = CopyOf(source);
        payloads.Single().SourcePayloadKey = "not_there";

        AssertRefused(await Copy(owner, drive, source, payloads: payloads), OdinClientErrorCode.FileNotFound);
    }

    [Test]
    public async Task ACopyThatNamesNoPayloadsCopiesEveryOneUnderItsOwnKey([Values] bool emptyList)
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var payloads = new List<TestPayloadDefinition>
        {
            SamplePayloadDefinitions.GetPayloadDefinitionWithThumbnail1(), SamplePayloadDefinitions.GetPayloadDefinition2()
        };
        payloads.ForEach(p => p.Iv = ByteArrayUtil.GetRndByteArray(16));
        var fileKey = KeyHeader.NewRandom16();
        var (upload, _, _, _) = await owner.Drives.Writer.CreateEncryptedFile(drive.Alias, Metadata(), new TransitOptions(),
            new UploadManifest { PayloadDescriptors = payloads.Select(p => p.ToPayloadDescriptor()).ToList() }, payloads,
            keyHeader: fileKey);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);

        var copy = await owner.Drives.Writer.CopyFile(drive.Alias, Metadata(),
            new CopyFileSourceV2 { DriveId = drive.Alias, FileId = upload.Content!.FileId }, emptyList ? [] : null,
            ZkTestFiles.WithNewIv(fileKey));

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.OK), copy.Error?.Content);
        foreach (var payload in payloads)
        {
            var read = await owner.Drives.Reader.GetPayloadAsync(drive.Alias, copy.Content!.FileId, payload.Key);
            Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), read.Error?.Content);
            var payloadKey = new KeyHeader { Iv = payload.Iv, AesKey = fileKey.AesKey };
            Assert.That(payloadKey.Decrypt(await read.Content!.ReadAsByteArrayAsync()), Is.EqualTo(payload.Content), payload.Key);
        }
    }

    [Test]
    public async Task ACopyOfAFileWithNoPayloadsIsRefused()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var fileKey = KeyHeader.NewRandom16();
        var (upload, _, _, _) = await owner.Drives.Writer.CreateEncryptedFile(drive.Alias, Metadata(), new TransitOptions(),
            keyHeader: fileKey);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);

        var copy = await owner.Drives.Writer.CopyFile(drive.Alias, Metadata(),
            new CopyFileSourceV2 { DriveId = drive.Alias, FileId = upload.Content!.FileId }, null, ZkTestFiles.WithNewIv(fileKey));

        AssertRefused(copy, OdinClientErrorCode.InvalidUpload);
    }

    [Test]
    public async Task ACopyAgainWithTheSameUniqueIdIsRefusedAndMakesNoSecondFile()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var source = await UploadSource(owner, drive);
        var uniqueId = Guid.NewGuid();

        var first = await CopyWithUniqueId(owner, drive, source, uniqueId);
        Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK), first.Error?.Content);

        var again = await CopyWithUniqueId(owner, drive, source, uniqueId);
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), again.Error?.Content);
        Assert.That(WebScaffold.GetErrorCode(again.Error!), Is.EqualTo(OdinClientErrorCode.ExistingFileWithUniqueId));
        await AssertIsCopy(owner, drive, first.Content!.FileId, source);
    }

    [Test]
    public async Task AnIvThatIsTheSourcesIsRefused()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var source = await UploadSource(owner, drive);

        AssertRefused(await Copy(owner, drive, source, source.FileKey), OdinClientErrorCode.MustRotateKeyHeaderIvWhenUpdating);
    }

    [Test]
    public async Task APayloadOrThumbnailTheStoreLostIsGone([Values] bool thumbnail)
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var source = await UploadSource(owner, drive);
        var stored = await StoredObjectPathsAsync(owner, drive, source.FileId);
        File.Delete(thumbnail ? stored.Last() : stored.First());

        var copy = await Copy(owner, drive, source);

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.Gone), copy.Error?.Content);
    }

    //

    // Internal: CopyMomentsIntoPhotosTests, S3PayloadStorageTests and PlanQuotaPathTests copy with them

    internal record Source(TargetDrive Drive, Guid FileId, KeyHeader FileKey, TestPayloadDefinition Payload);

    private static UploadFileMetadata Metadata() => SampleMetadataData.CreateWithContent(fileType: 100, "a file's content");

    internal static async Task<Source> UploadSource(OwnerSession owner, TargetDrive drive, long ttl = FileTtl.Never,
        byte[]? driveKey = null)
    {
        var payload = SamplePayloadDefinitions.GetPayloadDefinitionWithThumbnail1();
        payload.Iv = ByteArrayUtil.GetRndByteArray(16);
        payload.DescriptorContent = "the source's";
        var fileKey = KeyHeader.NewRandom16();
        var metadata = Metadata();
        metadata.Ttl = ttl;

        var (upload, _, _, _) = await owner.Drives.Writer.CreateEncryptedFile(drive.Alias, metadata, new TransitOptions(),
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload], keyHeader: fileKey,
            lockedKeyHeader: driveKey == null ? null : ZkBrowser.LockFileKey(fileKey, driveKey));
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        return new Source(drive, upload.Content!.FileId, fileKey, payload);
    }

    private static CopyFileSourceV2 SourceOf(Source source) => new() { DriveId = source.Drive.Alias, FileId = source.FileId };

    /// <summary>The source's payload, stored under another key</summary>
    private static List<PayloadCopy> CopyOf(Source source) =>
        [new PayloadCopy { SourcePayloadKey = source.Payload.Key, TargetPayloadKey = CopyKey }];

    internal static Task<ApiResponse<CreateFileResult>> Copy(IV2Caller caller, TargetDrive target, Source source,
        KeyHeader? fileKey = null, EncryptedKeyHeader? locked = null, List<PayloadCopy>? payloads = null) =>
        caller.Drives.Writer.CopyFile(target.Alias, Metadata(), SourceOf(source), payloads ?? CopyOf(source),
            fileKey ?? ZkTestFiles.WithNewIv(source.FileKey), locked);

    private static Task<ApiResponse<CreateFileResult>> CopyWithUniqueId(IV2Caller caller, TargetDrive target, Source source,
        Guid uniqueId)
    {
        var metadata = Metadata();
        metadata.AppData.UniqueId = uniqueId;
        return caller.Drives.Writer.CopyFile(target.Alias, metadata, SourceOf(source), CopyOf(source),
            ZkTestFiles.WithNewIv(source.FileKey));
    }

    private static void AssertRefused(ApiResponse<CreateFileResult> copy, OdinClientErrorCode code)
    {
        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), copy.Error?.Content);
        Assert.That(WebScaffold.GetErrorCode(copy.Error!), Is.EqualTo(code));
    }

    internal static async Task AssertIsCopy(IV2Caller caller, TargetDrive target, Guid fileId, Source source)
    {
        var payloadKey = new KeyHeader { Iv = source.Payload.Iv, AesKey = source.FileKey.AesKey };

        var payload = await caller.Drives.Reader.GetPayloadAsync(target.Alias, fileId, CopyKey);
        Assert.That(payload.StatusCode, Is.EqualTo(HttpStatusCode.OK), payload.Error?.Content);
        Assert.That(payloadKey.Decrypt(await payload.Content!.ReadAsByteArrayAsync()), Is.EqualTo(source.Payload.Content));

        var size = source.Payload.Thumbnails.Single();
        var thumbnail = await caller.Drives.Reader.GetThumbnailAsync(target.Alias, fileId, CopyKey, size.PixelWidth, size.PixelHeight, directMatchOnly: true);
        Assert.That(thumbnail.StatusCode, Is.EqualTo(HttpStatusCode.OK), thumbnail.Error?.Content);
        Assert.That(payloadKey.Decrypt(await thumbnail.Content!.ReadAsByteArrayAsync()), Is.EqualTo(size.Content));
    }
}
