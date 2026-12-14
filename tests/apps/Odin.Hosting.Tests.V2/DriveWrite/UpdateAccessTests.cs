using System;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography;
using Odin.Core.Exceptions;
using Odin.Core.Storage;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Drives.FileSystem.Base.Upload;

namespace Odin.Hosting.Tests.V2.DriveWrite;

/// <summary>
/// Who a V2 file update answers before it looks the file up: the drive's read-or-write rule first, so a caller who may
/// neither read nor change a drive can't tell whether the drive, or a file on it, exists.
/// </summary>
[TestFixture]
public class UpdateAccessTests : V2Fixture
{
    private static FileUpdateInstructionSetV2 LocalUpdate() => new()
    {
        Locale = UpdateLocale.Local,
        TransferIv = ByteArrayUtil.GetRndByteArray(16),
        Recipients = null,
        Manifest = new UploadManifest { PayloadDescriptors = [] }
    };

    [Test]
    public async Task ACallerWhoMayNeitherReadNorWriteTheDriveIsRefusedAlike()
    {
        var owner = await LoginAsOwner();
        var theirs = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(theirs, "not the app's", allowAnonymousReads: false);
        var metadata = SampleMetadataData.Create(fileType: 100);
        metadata.AppData.UniqueId = Guid.NewGuid();
        var upload = await owner.Drives.Writer.UploadNewMetadata(theirs.Alias, metadata);
        Assert.That(upload.IsSuccessStatusCode, Is.True, upload.Error?.Content);

        var granted = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(granted, "the app's", allowAnonymousReads: false);
        var app = await AppSession.SetupAsync(owner, granted, DrivePermission.ReadWrite);

        var missingDrive = Guid.NewGuid();
        foreach (var (driveId, uniqueId, fileId, what) in new[]
                 {
                     (theirs.Alias.Value, metadata.AppData.UniqueId.Value, upload.Content!.FileId, "a file that exists"),
                     (theirs.Alias.Value, Guid.NewGuid(), Guid.NewGuid(), "a file that doesn't"),
                     (missingDrive, Guid.NewGuid(), Guid.NewGuid(), "a drive that doesn't")
                 })
        {
            var byUniqueId = await app.Drives.Writer.UpdateFileByUniqueId(driveId, uniqueId, LocalUpdate(),
                SampleMetadataData.Create(fileType: 100), []);
            var byFileId = await app.Drives.Writer.UpdateFileByFileId(driveId, fileId, LocalUpdate(),
                SampleMetadataData.Create(fileType: 100), []);
            foreach (var response in new[] { byUniqueId, byFileId })
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), $"{what}: {response.Error?.Content}");
                Assert.That(response.Error?.Content, Does.Contain($"\"Forbidden: Unauthorized access to drive [{driveId}]\""),
                    $"{what}: the refusal says no more than for any other drive");
            }
        }

        var owners = await owner.Drives.Writer.UpdateFileByUniqueId(missingDrive, Guid.NewGuid(), LocalUpdate(),
            SampleMetadataData.Create(fileType: 100), []);
        DriveAsserts.AssertRejected(owners, OdinClientErrorCode.InvalidDrive);
    }

    /// <summary>
    /// A guest holding no grant on a public drive still edits their comment there, as the comment rule and the read rule let
    /// them: the update's early refusal takes the drive's public reads into account.
    /// </summary>
    [Test]
    public async Task AGuestWithNoGrantOnAPublicDriveEditsTheirCommentThere()
    {
        var owner = await LoginAsOwner();
        var channel = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(channel, "public channel", allowAnonymousReads: true);
        var post = await AppFileUploads.SeedTextFileAsync(owner, channel, "post");

        var elsewhere = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(elsewhere, "the guest's", allowAnonymousReads: false);
        var guest = await GuestSession.SetupAsync(owner, new PermissionSetGrantRequest
        {
            Drives = [new DriveGrantRequest { PermissionedDrive = new PermissionedDrive { Drive = elsewhere, Permission = DrivePermission.Read } }],
            PermissionSet = default!
        });

        var comments = new DriveWriterV2Client(guest.Identity, guest.Factory, FileSystemType.Comment);
        var metadata = SampleMetadataData.CreateWithContent(fileType: 101, "a comment", AccessControlList.Anonymous);
        metadata.AppData.UniqueId = Guid.NewGuid();
        metadata.ReferencedFile = new GlobalTransitIdFileIdentifier { GlobalTransitId = post.GlobalTransitId!.Value, TargetDrive = channel };
        var comment = await comments.CreateNewUnencryptedFile(channel.Alias, metadata, new UploadManifest { PayloadDescriptors = [] }, []);
        Assert.That(comment.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"arrange: {comment.Error?.Content}");

        metadata.AppData.Content = "an edited comment";
        metadata.VersionTag = comment.Content!.NewVersionTag;
        var edit = await comments.UpdateFileByUniqueId(channel.Alias, metadata.AppData.UniqueId.Value, LocalUpdate(), metadata, []);
        Assert.That(edit.StatusCode, Is.EqualTo(HttpStatusCode.OK), edit.Error?.Content);
    }
}
