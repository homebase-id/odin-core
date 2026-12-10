#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Crypto;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;
using Odin.Services.Drives.Shares;
using Odin.Services.Membership.Circles;
using Odin.Services.Peer.Encryption;
using Odin.Services.Util;

namespace Odin.Hosting.Tests.V2.Ported.Peer;

/// <summary>
/// The Location app's Emergency Location Access circle, as a new identity has it: an emergency contact reads the Location
/// drive only through the time-boxed read, inside the drive's own 7-day window, never through a normal read; and the
/// drive converts to Private Share, whose files the owner shares with the circle (chat-kmp #3172).
/// </summary>
[TestFixture]
public class LocationEmergencyAccessTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    private static Guid LocationDriveId => LocationApp.LocationDrive.Alias.Value;

    private static Guid EmergencyCircleId => LocationApp.EmergencyLocationAccessCircle.Id.Value;

    private const long SevenDaysInSeconds = 7 * 24 * 60 * 60;

    [Test]
    public async Task AnEmergencyContactReadsTheLocationDriveOnlyThroughTheTimeBoxedRead()
    {
        var (frodo, sam) = await FrodoWithSamInHisEmergencyCircleAsync();

        // A location file a connection may read (the app's own files are the owner's alone until they are shared)
        var metadata = SampleMetadataData.Create(fileType: 5610, acl: AccessControlList.Connected, allowDistribution: false);
        metadata.AppData.Content = "a position";
        var upload = await frodo.Drives.Writer.UploadNewMetadata(LocationDriveId, metadata);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var fileId = upload.Content!.FileId;

        // The drive states its own window, and Sam's grant is time-boxed by it: with full Read there would be no window
        var drive = await frodo.Admin.GetDrive(LocationApp.LocationDrive);
        Assert.That(drive.Attributes?.GetValueOrDefault(TemporalRead.MaxAgeAttributeKey), Is.EqualTo(SevenDaysInSeconds.ToString()));
        var verify = await sam.Drives.Peer.VerifyTemporalAccessAsync(frodo.Identity, LocationDriveId);
        Assert.That(verify.StatusCode, Is.EqualTo(HttpStatusCode.OK), verify.Error?.Content);
        Assert.That(verify.Content!.HasAccess, Is.True);
        Assert.That(verify.Content.WindowSeconds, Is.EqualTo(SevenDaysInSeconds), "null would mean the circle holds full Read");

        var temporal = await sam.Drives.Peer.TemporalGetFileHeaderAsync(frodo.Identity, LocationDriveId, fileId);
        Assert.That(temporal.StatusCode, Is.EqualTo(HttpStatusCode.OK), temporal.Error?.Content);
        Assert.That(temporal.Content!.FileMetadata.AppData.Content, Is.EqualTo("a position"));

        var normal = await sam.Drives.Peer.GetFileHeaderAsync(frodo.Identity, LocationDriveId, fileId);
        Assert.That(normal.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden),
            "an emergency contact must not read the Location drive through a normal read");
    }

    [Test]
    public async Task TheLocationDriveConvertsToPrivateShare()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var (zkMasterKey, _, _) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(frodo, OwnerLogin.DefaultPassword);

        var converted = await ZkAppSteps.ConvertDriveAsync(frodo, zkMasterKey, LocationDriveId, DriveSharingModel.SelectiveShare);

        var drive = await frodo.Admin.GetDrive(LocationApp.LocationDrive);
        Assert.That(drive.SharingModel, Is.EqualTo(DriveSharingModel.SelectiveShare));
        Assert.That(ZkBrowser.Open(drive.ZkMasterKeyEncryptedStorageKey, zkMasterKey), Is.EqualTo(converted.DriveKey),
            "the drive keeps its key, now only in the browser's copy");
    }

    [Test]
    public async Task OnTheConvertedDriveAnEmergencyContactReadsASharedFileAndItsPayloadOnlyThroughTheTimeBoxedRead()
    {
        var (frodo, sam) = await FrodoWithSamInHisEmergencyCircleAsync();
        var (zkMasterKey, _, _) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(frodo, OwnerLogin.DefaultPassword);
        var converted = await ZkAppSteps.ConvertDriveAsync(frodo, zkMasterKey, LocationDriveId, DriveSharingModel.SelectiveShare);

        // The circle takes shares although it grants no Read: its time-boxed read counts for them.  Its key is a stand-in
        // the server can't open, as the Location app would set it
        var (scope, ctx) = await MigrationContextAsync(frodo);
        await scope.Resolve<CircleShareKeyService>().SetShareKeyAsync(new GuidId(EmergencyCircleId), AppCircles.ShareKeyBlob(), ctx);

        var payload = SamplePayloadDefinitions.GetPayloadDefinitionWithThumbnail1();
        payload.Iv = ByteArrayUtil.GetRndByteArray(16);
        var fileKey = KeyHeader.NewRandom16();
        var metadata = SampleMetadataData.Create(fileType: 5610, acl: AccessControlList.OwnerOnly, allowDistribution: false);
        metadata.AppData.Content = "an hour of positions";
        var (upload, _, _, _) = await frodo.Drives.Writer.CreateEncryptedFile(LocationDriveId, metadata, transitOptions: null!,
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload], keyHeader: fileKey,
            lockedKeyHeader: ZkBrowser.LockFileKey(fileKey, converted.DriveKey),
            shares: [new ShareRequest { CircleId = EmergencyCircleId, Permissions = DrivePermission.Read, LockedFileKey = LockedFileKey() }]);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var fileId = upload.Content!.FileId;

        var header = await sam.Drives.Peer.TemporalGetFileHeaderAsync(frodo.Identity, LocationDriveId, fileId);
        Assert.That(header.StatusCode, Is.EqualTo(HttpStatusCode.OK), header.Error?.Content);
        Assert.That(header.Content!.SharedSecretEncryptedKeyHeader.Type, Is.EqualTo(EncryptionType.Share),
            "the share's locked file key, which only his device opens");

        var bytes = await sam.Drives.Peer.TemporalGetPayloadAsync(frodo.Identity, LocationDriveId, fileId, payload.Key);
        Assert.That(bytes.StatusCode, Is.EqualTo(HttpStatusCode.OK), bytes.Error?.Content);
        Assert.That(await bytes.Content!.ReadAsByteArrayAsync(), Is.Not.Empty);

        var normal = await sam.Drives.Peer.GetFileHeaderAsync(frodo.Identity, LocationDriveId, fileId);
        Assert.That(normal.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "never through a normal read, shared or not");
    }

    // Sam asks, and Frodo puts him in his Emergency Location Access circle
    private async Task<(OwnerSession Frodo, OwnerSession Sam)> FrodoWithSamInHisEmergencyCircleAsync()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        var send = await sam.Connections.SendConnectionRequest(frodo.Identity);
        Assert.That(send.StatusCode, Is.EqualTo(HttpStatusCode.OK), send.Error?.Content);
        var accept = await frodo.Connections.AcceptConnectionRequest(sam.Identity, [EmergencyCircleId]);
        Assert.That(accept.StatusCode, Is.EqualTo(HttpStatusCode.OK), accept.Error?.Content);
        return (frodo, sam);
    }

    // A file key locked with the circle key: a stand-in of the right shape, which the server can't open
    private static byte[] LockedFileKey()
    {
        var key = ByteArrayUtil.GetRndByteArray(DriveShareService.LockedFileKeyLength);
        key[0] = CircleShareKeyService.FormatVersion;
        return key;
    }
}
