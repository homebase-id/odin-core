#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Cryptography.Crypto;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Hosting.UnifiedV2.Circles;
using Odin.Hosting.Tests._Universal.ApiClient.Connections;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Services.Apps.Platform;
using Odin.Services.Base;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Membership.Connections;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;
using Odin.Services.Drives.Shares;
using Odin.Services.Membership.Circles;
using Odin.Services.Peer.Encryption;
using Odin.Services.Util;

namespace Odin.Hosting.Tests.V2.Ported.Peer;

/// <summary>
/// The Location app's Emergency Location Access circle: an emergency contact reads the Location drive only through the
/// time-boxed read, inside the drive's 7-day window, never through a normal read, and only the files the Location app
/// shares with the circle (chat-kmp #3172).  A new identity's drive is Private Share, made by the owner's browser; an
/// older identity's is Server Share until its app converts it.
/// </summary>
[TestFixture]
public class LocationEmergencyAccessTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    private static Guid LocationDriveId => LocationApp.LocationDrive.Alias.Value;

    private static Guid EmergencyCircleId => LocationApp.EmergencyLocationAccessCircle.Id.Value;

    private const long SevenDaysInSeconds = 7 * 24 * 60 * 60;

    [Test]
    public async Task ANewIdentitysBrowserMakesTheLocationDrivePrivateShareWithItsWindowAndCircle()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        Assert.That((await frodo.Admin.GetDrives()).Any(d => d.TargetDriveInfo == LocationApp.LocationDrive), Is.False,
            "the server doesn't make it");
        var definitions = Host.GetTenantScope(frodo.Identity.DomainName).Resolve<CircleDefinitionService>();
        Assert.That(await definitions.GetCircleAsync(EmergencyCircleId), Is.Null, "the circle waits for its drive");

        var made = await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        Assert.That(made.Keys, Does.Contain(LocationDriveId), "the browser makes it at the password login");

        var drive = await frodo.Admin.GetDrive(LocationApp.LocationDrive);
        Assert.That(drive.SharingModel, Is.EqualTo(DriveSharingModel.SelectiveShare));
        Assert.That(drive.Attributes?.GetValueOrDefault(TemporalRead.MaxAgeAttributeKey), Is.EqualTo(SevenDaysInSeconds.ToString()),
            "the drive states its own window");
        var circle = await definitions.GetCircleAsync(EmergencyCircleId);
        Assert.That(circle!.DriveGrants.Single().PermissionedDrive.Permission, Is.EqualTo(DrivePermission.ConditionalTemporalRead),
            "its circle comes with it, with the time-boxed read");
    }

    [Test]
    public async Task OnAnOlderIdentitysServerShareDriveAnEmergencyContactReadsOnlyThroughTheTimeBoxedRead()
    {
        var frodo = await FrodoAsAnOlderIdentityAsync();
        var sam = await WithSamInHisEmergencyCircleAsync(frodo);
        // Sam's Location drive and app, whose drive key Frodo's app fetches: as an older identity has them
        await GiveTheDrivesAnOlderIdentityHasAsync(sam, LocationApp.AppId);

        // A location file a connection may read (the app's own files are the owner's alone until they are shared)
        var metadata = SampleMetadataData.Create(fileType: 5610, acl: AccessControlList.Connected, allowDistribution: false);
        metadata.AppData.Content = "a position";
        var upload = await frodo.Drives.Writer.UploadNewMetadata(LocationDriveId, metadata);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var fileId = upload.Content!.FileId;

        // Sam's grant is time-boxed, by the server's default window: with full Read there would be no window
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
    public async Task AnOlderIdentitysLocationDriveConvertsToPrivateShare()
    {
        var frodo = await FrodoAsAnOlderIdentityAsync();
        var (zkMasterKey, _, _) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(frodo, OwnerLogin.DefaultPassword);

        var converted = await ZkAppSteps.ConvertDriveAsync(frodo, zkMasterKey, LocationDriveId, DriveSharingModel.SelectiveShare);

        var drive = await frodo.Admin.GetDrive(LocationApp.LocationDrive);
        Assert.That(drive.SharingModel, Is.EqualTo(DriveSharingModel.SelectiveShare));
        Assert.That(ZkBrowser.Open(drive.ZkMasterKeyEncryptedStorageKey, zkMasterKey), Is.EqualTo(converted.DriveKey),
            "the drive keeps its key, now only in the browser's copy");
    }

    [TestCase(false, TestName = "OnANewIdentityAnEmergencyContactReadsASharedFileAndItsPayloadOnlyThroughTheTimeBoxedRead")]
    [TestCase(true, TestName = "OnAnOlderIdentitysConvertedDriveAnEmergencyContactReadsASharedFileAndItsPayloadOnlyThroughTheTimeBoxedRead")]
    public async Task AnEmergencyContactReadsASharedFileAndItsPayloadOnlyThroughTheTimeBoxedRead(bool olderIdentity)
    {
        OwnerSession frodo, sam;
        byte[] zkMasterKey, driveKey;
        if (olderIdentity)
        {
            // Sam joined while the drive was Server Share; then the owner's browser converts it
            frodo = await FrodoAsAnOlderIdentityAsync();
            sam = await WithSamInHisEmergencyCircleAsync(frodo);
            (zkMasterKey, _, _) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(frodo, OwnerLogin.DefaultPassword);
            driveKey = (await ZkAppSteps.ConvertDriveAsync(frodo, zkMasterKey, LocationDriveId, DriveSharingModel.SelectiveShare)).DriveKey;
        }
        else
        {
            (frodo, zkMasterKey, driveKey) = await FrodoAsANewIdentityAsync();
            sam = await WithSamInHisEmergencyCircleAsync(frodo);
        }

        // The Location app signs in with its own token and its zero-knowledge key, as the phone does since multi-app sign-in
        var (location, _) = await ZkAppSteps.SignInAsync(frodo, LocationApp.AppId, zkMasterKey);

        // The Location app, on its own token, keys its circle and shares with it.  The circle takes shares although it grants
        // no Read: its time-boxed read counts for them.  The key is a stand-in the server can't open
        var setKey = await location.RefitFor<ICircleShareKeyHttpClient>().SetShareKey(EmergencyCircleId,
            new CircleShareKeyData { AppKeyLockedShareKey = AppCircles.ShareKeyBlob() });
        Assert.That(setKey.StatusCode, Is.EqualTo(HttpStatusCode.OK), setKey.Error?.Content);

        // Only Read: the circle may write nothing, so a share asking Write is refused
        var refusedKey = KeyHeader.NewRandom16();
        var refusedMetadata = SampleMetadataData.Create(fileType: 5610, acl: AccessControlList.OwnerOnly, allowDistribution: false);
        refusedMetadata.AppData.Content = "not for writing";
        var refused = Assert.ThrowsAsync<Exception>(() => location.Drives.Writer.CreateEncryptedFile(LocationDriveId, refusedMetadata,
            transitOptions: null!, keyHeader: refusedKey, lockedKeyHeader: ZkBrowser.LockFileKey(refusedKey, driveKey),
            shares: [new ShareRequest { CircleId = EmergencyCircleId, Permissions = DrivePermission.Read | DrivePermission.Write, LockedFileKey = LockedFileKey() }]),
            "a share asking Write of a circle that may only read");
        Assert.That(refused!.Message, Does.EndWith(nameof(OdinClientErrorCode.ArgumentError)));

        var payload = SamplePayloadDefinitions.GetPayloadDefinitionWithThumbnail1();
        payload.Iv = ByteArrayUtil.GetRndByteArray(16);
        var fileKey = KeyHeader.NewRandom16();
        var metadata = SampleMetadataData.Create(fileType: 5610, acl: AccessControlList.OwnerOnly, allowDistribution: false);
        metadata.AppData.Content = "an hour of positions";
        var (upload, _, _, uploadedPayloads) = await location.Drives.Writer.CreateEncryptedFile(LocationDriveId, metadata, transitOptions: null!,
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload], keyHeader: fileKey,
            lockedKeyHeader: ZkBrowser.LockFileKey(fileKey, driveKey),
            shares: [new ShareRequest { CircleId = EmergencyCircleId, Permissions = DrivePermission.Read, LockedFileKey = LockedFileKey() }]);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var fileId = upload.Content!.FileId;

        var header = await sam.Drives.Peer.TemporalGetFileHeaderAsync(frodo.Identity, LocationDriveId, fileId);
        Assert.That(header.StatusCode, Is.EqualTo(HttpStatusCode.OK), header.Error?.Content);
        Assert.That(header.Content!.SharedSecretEncryptedKeyHeader.Type, Is.EqualTo(EncryptionType.Share),
            "the share's locked file key, which only his device opens");

        // The payload as stored, with no key header: his device opens it with the file key from the share
        var bytes = await sam.Drives.Peer.TemporalGetPayloadAsync(frodo.Identity, LocationDriveId, fileId, payload.Key);
        Assert.That(bytes.StatusCode, Is.EqualTo(HttpStatusCode.OK), bytes.Error?.Content);
        Assert.That((await bytes.Content!.ReadAsByteArrayAsync()).ToBase64(), Is.EqualTo(uploadedPayloads.Single().EncryptedContent64));
        Assert.That(bytes.Headers.Contains(HttpHeaderConstants.SharedSecretEncryptedKeyHeader64), Is.False);

        var thumb = payload.Thumbnails.Single();
        var thumbnail = await sam.Drives.Peer.TemporalGetThumbnailAsync(frodo.Identity, LocationDriveId, fileId, payload.Key,
            thumb.PixelWidth, thumb.PixelHeight);
        Assert.That(thumbnail.StatusCode, Is.EqualTo(HttpStatusCode.OK), thumbnail.Error?.Content);
        Assert.That(thumbnail.Headers.Contains(HttpHeaderConstants.SharedSecretEncryptedKeyHeader64), Is.False);

        // Never through a normal read, shared or not: not the header, the payload or a query
        var normal = await sam.Drives.Peer.GetFileHeaderAsync(frodo.Identity, LocationDriveId, fileId);
        Assert.That(normal.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "the normal header read");
        var normalPayload = await sam.Drives.Peer.GetPayloadAsync(frodo.Identity, LocationDriveId, fileId, payload.Key);
        Assert.That(normalPayload.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "the normal payload read");
        var normalQuery = await sam.Drives.Peer.QueryBatchAsync(frodo.Identity, LocationDriveId, new QueryBatchRequest
        {
            QueryParams = new FileQueryParamsV1 { TargetDrive = LocationApp.LocationDrive },
            ResultOptionsRequest = new QueryBatchResultOptionsRequest { MaxRecords = 100, IncludeMetadataHeader = true }
        });
        Assert.That(normalQuery.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "the normal query");
    }

    [Test]
    public async Task TheLocationAppSetsItsOlderEmergencyCircleToTheTimeBoxedRead()
    {
        // A circle made before: full Read.  The Location app, which reads its drive, moves it to the declared grant itself
        var frodo = await FrodoAsAnOlderIdentityAsync();
        var (scope, _) = await MigrationContextAsync(frodo);
        var definitions = scope.Resolve<CircleDefinitionService>();
        var older = await definitions.GetCircleAsync(EmergencyCircleId);
        older!.DriveGrants = [ReadOnLocation(DrivePermission.Read)];
        await definitions.UpdateAsync(older, skipValidation: true);

        var location = await AppSession.ForRegisteredAppAsync(frodo, LocationApp.AppId);
        var network = new UniversalCircleNetworkApiClient(location.Identity, location.Factory);
        older.DriveGrants = [ReadOnLocation(DrivePermission.ConditionalTemporalRead)];
        var update = await network.UpdateCircleDefinition(older);
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);

        var after = await definitions.GetCircleAsync(EmergencyCircleId);
        Assert.That(after!.DriveGrants.Single().PermissionedDrive.Permission, Is.EqualTo(DrivePermission.ConditionalTemporalRead));
    }

    [Test]
    public async Task TheLocationAppAddsAnEmergencyContactAfterTheConversion()
    {
        var frodo = await FrodoAsAnOlderIdentityAsync();
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var review = await new V2ConnectionNetworkClient(frodo.Identity, frodo.Factory).MarkReviewedAsync(sam.Identity);
        Assert.That(review.StatusCode, Is.EqualTo(HttpStatusCode.OK), review.Error?.Content);
        var (zkMasterKey, _, _) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(frodo, OwnerLogin.DefaultPassword);
        await ZkAppSteps.ConvertDriveAsync(frodo, zkMasterKey, LocationDriveId, DriveSharingModel.SelectiveShare);

        var location = await AppSession.ForRegisteredAppAsync(frodo, LocationApp.AppId);
        var add = await new V2ConnectionNetworkClient(location.Identity, location.Factory).GrantCircleAsync(EmergencyCircleId, sam.Identity);
        Assert.That(add.StatusCode, Is.EqualTo(HttpStatusCode.OK), add.Error?.Content);

        var icr = await Host.GetTenantScope(frodo.Identity.DomainName).Resolve<CircleNetworkStorage>().GetAsync(sam.Identity);
        Assert.That(icr!.PeerKeyStore.CircleGrants.ContainsKey(new GuidId(EmergencyCircleId)) ||
                    icr.PeerKeyStore.DepositedGrants.Any(d => d.CircleId == new GuidId(EmergencyCircleId)), Is.True,
            "Sam is in the circle, as a grant or a deposit awaiting the owner");
    }

    [Test]
    public async Task TheLocationAppReachesItsEmergencyContactsOnItsOwnToken()
    {
        var frodo = await FrodoAsAnOlderIdentityAsync();
        var sam = await WithSamInHisEmergencyCircleAsync(frodo);
        // Sam's Location drive and app, whose drive key Frodo's app fetches: as an older identity has them
        await GiveTheDrivesAnOlderIdentityHasAsync(sam, LocationApp.AppId);

        // Frodo's Location app seals the circle key to Sam's Location drive: it fetches that drive's public key
        var location = await AppSession.ForRegisteredAppAsync(frodo, LocationApp.AppId);
        var key = await location.RefitFor<IPeerAppDriveHttpClientApiV2>().GetDriveWriteOnlyPublicKey(sam.Identity.DomainName,
            LocationApp.Definition.AppSlug.ToString(), PlatformApps.DriveDefinition(LocationApp.LocationDrive).DriveSlug.ToString());
        Assert.That(key.StatusCode, Is.EqualTo(HttpStatusCode.OK), key.Error?.Content);
        Assert.That(key.Content!.PublicKeyJwk, Is.EqualTo((await sam.Admin.GetDrive(LocationApp.LocationDrive)).WriteOnlyPublicKeyJwk),
            "Sam's Location drive's key");

        // Sam's Location app reads Frodo's through the time-boxed read
        var samsLocation = await AppSession.ForRegisteredAppAsync(sam, LocationApp.AppId);
        var verify = await samsLocation.Drives.Peer.VerifyTemporalAccessAsync(frodo.Identity, LocationDriveId);
        Assert.That(verify.StatusCode, Is.EqualTo(HttpStatusCode.OK), verify.Error?.Content);
        Assert.That(verify.Content!.HasAccess, Is.True);
    }

    private static DriveGrantRequest ReadOnLocation(DrivePermission permission) => new()
    {
        PermissionedDrive = new PermissionedDrive { Drive = LocationApp.LocationDrive, Permission = permission }
    };

    // Frodo's Location drive, app and circle as an older identity has them: the drive Server Share, made by the server
    private async Task<OwnerSession> FrodoAsAnOlderIdentityAsync()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        await GiveTheDrivesAnOlderIdentityHasAsync(frodo, LocationApp.AppId);
        return frodo;
    }

    // As a new identity's browser makes them at the first password login: the drive Private Share, with its keys
    private async Task<(OwnerSession Frodo, byte[] ZkMasterKey, byte[] DriveKey)> FrodoAsANewIdentityAsync()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var made = await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        return (frodo, zkMasterKey, made[LocationDriveId].DriveKey);
    }

    // Sam asks, and Frodo puts him in his Emergency Location Access circle
    private async Task<OwnerSession> WithSamInHisEmergencyCircleAsync(OwnerSession frodo)
    {
        var sam = await LoginAsOwner(Identities.Sam);
        var send = await sam.Connections.SendConnectionRequest(frodo.Identity);
        Assert.That(send.StatusCode, Is.EqualTo(HttpStatusCode.OK), send.Error?.Content);
        var accept = await frodo.Connections.AcceptConnectionRequest(sam.Identity, [EmergencyCircleId]);
        Assert.That(accept.StatusCode, Is.EqualTo(HttpStatusCode.OK), accept.Error?.Content);
        return sam;
    }

    // A file key locked with the circle key: a stand-in of the right shape, which the server can't open
    private static byte[] LockedFileKey()
    {
        var key = ByteArrayUtil.GetRndByteArray(DriveShareService.LockedFileKeyLength);
        key[0] = CircleShareKeyService.FormatVersion;
        return key;
    }
}
