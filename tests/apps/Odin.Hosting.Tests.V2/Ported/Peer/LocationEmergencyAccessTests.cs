#nullable enable
using System;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;

namespace Odin.Hosting.Tests.V2.Ported.Peer;

/// <summary>
/// The Location app's Emergency Location Access circle, as a new identity has it: an emergency contact reads the Location
/// drive only through the time-boxed read, inside the drive's own 7-day window, never through a normal read; and the
/// drive converts to Private Share, so its files can be shared with the circle (chat-kmp #3172).
/// </summary>
[TestFixture]
public class LocationEmergencyAccessTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    private static Guid LocationDriveId => LocationApp.LocationDrive.Alias.Value;

    private const long SevenDaysInSeconds = 7 * 24 * 60 * 60;

    [Test]
    public async Task AnEmergencyContactReadsTheLocationDriveOnlyThroughTheTimeBoxedRead()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);

        // Sam asks, and Frodo puts him in his Emergency Location Access circle
        var send = await sam.Connections.SendConnectionRequest(frodo.Identity);
        Assert.That(send.StatusCode, Is.EqualTo(HttpStatusCode.OK), send.Error?.Content);
        var accept = await frodo.Connections.AcceptConnectionRequest(sam.Identity,
            [LocationApp.EmergencyLocationAccessCircle.Id]);
        Assert.That(accept.StatusCode, Is.EqualTo(HttpStatusCode.OK), accept.Error?.Content);

        // A location file a connection may read (the app's own files are the owner's alone until they are shared)
        var metadata = SampleMetadataData.Create(fileType: 5610, acl: AccessControlList.Connected, allowDistribution: false);
        metadata.AppData.Content = "a position";
        var upload = await frodo.Drives.Writer.UploadNewMetadata(LocationDriveId, metadata);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var fileId = upload.Content!.FileId;

        // A time-boxed grant, with the drive's own window: not full Read, which has no window at all
        var verify = await sam.Drives.Peer.VerifyTemporalAccessAsync(frodo.Identity, LocationDriveId);
        Assert.That(verify.StatusCode, Is.EqualTo(HttpStatusCode.OK), verify.Error?.Content);
        Assert.That(verify.Content!.HasAccess, Is.True);
        Assert.That(verify.Content.WindowSeconds, Is.EqualTo(SevenDaysInSeconds),
            "the Location drive's window; null would mean the circle holds full Read");

        var temporal = await sam.Drives.Peer.TemporalGetFileHeaderAsync(frodo.Identity, LocationDriveId, fileId);
        Assert.That(temporal.StatusCode, Is.EqualTo(HttpStatusCode.OK), temporal.Error?.Content);
        Assert.That(temporal.Content!.FileMetadata.AppData.Content, Is.EqualTo("a position"));

        var normal = await sam.Drives.Peer.GetFileHeaderAsync(frodo.Identity, LocationDriveId, fileId);
        Assert.That(normal.IsSuccessStatusCode, Is.False,
            $"an emergency contact must not read the Location drive through a normal read; got {normal.StatusCode}");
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
}
