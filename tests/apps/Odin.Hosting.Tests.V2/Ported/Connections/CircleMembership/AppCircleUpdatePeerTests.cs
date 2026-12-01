#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Test.Helpers;
using Odin.Hosting.Controllers.OwnerToken.Drive;
using Odin.Hosting.Tests._Universal.ApiClient.Owner.DriveManagement;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.AppAPI.ApiClient.Membership.Circles;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;

namespace Odin.Hosting.Tests.V2.Ported.Connections.CircleMembership;

/// <summary>
/// An app updating a circle it owns (#2243), as the member sees it over peer: the update reaches a member's live
/// access at once, and a re-grant converting on the member's peer call leaves the app grants made through the
/// circle as they were.
/// </summary>
[TestFixture]
public class AppCircleUpdatePeerTests : V2Fixture
{
    private const int MessageFileType = 7030;

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    /// <summary>
    /// Sam's context on Frodo is cached by his token.  An update that widens the circle has to reach it: Sam, who
    /// read through the circle before, can write through it right after.
    /// </summary>
    [Test]
    public async Task AppUpdateReachesAMembersCachedAccessAtOnce()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.CreatePeerDriveAsync(frodo, sam, DrivePermission.Read, "baseline");

        var (app, drive) = await AppOwningADriveAsync(frodo);
        var circleId = await AppCreatesCircleAsync(app, drive, DrivePermission.Read);
        await GrantSamAsync(frodo, sam, circleId);

        // Builds and caches Sam's context on Frodo, with the circle as it is: Read
        await sam.Drives.Peer.GetFileHeaderAsync(frodo.Identity, drive.Alias, Guid.NewGuid());

        var update = await app.RefitFor<IAppCircleDefinitionClient>()
            .UpdateCircleDefinition(await WithGrantAsync(frodo, circleId, drive, DrivePermission.Read | DrivePermission.Write));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);

        var metadata = SampleMetadataData.Create(fileType: MessageFileType, acl: AccessControlList.Connected, allowDistribution: true);
        metadata.AppData.Content = "written with the Write the update added";
        var send = await sam.Drives.PeerWriter.SendUnencryptedFileOverPeer(frodo.Identity, drive, metadata);
        Assert.That(send.IsSuccessStatusCode, Is.True, $"write-over-peer send failed: {send.StatusCode}");

        await sam.Sync.DrainOutboxAsync();
        await frodo.Sync.ProcessInboxAsync(drive);

        var landed = await QueryByGtid(frodo, drive, send.Content!.RemoteGlobalTransitIdFileIdentifier!.GlobalTransitId);
        Assert.That(landed, Is.Not.Null, "Sam's write should land: the update must reach his cached access");
    }

    /// <summary>
    /// The app grants a circle carries were minted with it and keep their keys: a re-grant that converts on Sam's peer
    /// call replaces his circle grant, and leaves his app grant for the circle keyed.
    /// </summary>
    [Test]
    public async Task RegrantConvertingOnAPeerCallKeepsTheAppGrantsKeys()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.CreatePeerDriveAsync(frodo, sam, DrivePermission.Read, "baseline");

        // The circle grants Write on the app's drive; the app hands its members Read there, keyed when the owner adds them
        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();
        await frodo.Admin.CreateDrive(drive, "the app's own", allowAnonymousReads: false);
        var circleId = Guid.NewGuid();
        await frodo.Admin.CreateCircle(circleId, $"{circleId:N} app's", new PermissionSetGrantRequest { Drives = [AppCircles.WriteOn(drive)] },
            appId);
        var app = await AppSession.SetupAsync(frodo, drive, DrivePermission.All, [], authorizedCircles: [circleId],
            circleMemberGrantRequest: new PermissionSetGrantRequest { Drives = [AppCircles.On(drive, DrivePermission.Read)] },
            knownAppId: appId);
        await HandDriveToAppAsync(frodo, drive, appId);

        await GrantSamAsync(frodo, sam, circleId);
        Assert.That(AppGrantOn(await SamsStoreAsync(frodo), appId, circleId, drive).IsKeyedRead, Is.True,
            "arrange: the owner's add mints the app grant with the key");

        var update = await app.RefitFor<IAppCircleDefinitionClient>()
            .UpdateCircleDefinition(await WithGrantAsync(frodo, circleId, drive, DrivePermission.Read | DrivePermission.Write));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        Assert.That((await SamsStoreAsync(frodo)).DepositedGrants.Single(d => d.CircleId == circleId).Regrant, Is.True,
            "arrange: the new Read is deposited as a re-grant");

        // Any peer call of Sam's converts it
        await sam.Drives.Peer.GetFileHeaderAsync(frodo.Identity, drive.Alias, Guid.NewGuid());

        var store = await SamsStoreAsync(frodo);
        Assert.That(store.DepositedGrants.Any(d => d.CircleId == circleId), Is.False, "the re-grant should have converted");
        Assert.That(store.CircleGrants[circleId].KeyStoreKeyEncryptedDriveGrants.Single(g => g.PermissionedDrive.Drive == drive).IsKeyedRead,
            Is.True, "the circle grant now carries the key");
        Assert.That(AppGrantOn(store, appId, circleId, drive).IsKeyedRead, Is.True, "the app grant keeps its key");
    }

    private async Task<PeerKeyStore> SamsStoreAsync(OwnerSession frodo)
    {
        var icr = await Host.GetTenantScope(frodo.Identity.DomainName).Resolve<CircleNetworkStorage>().GetAsync(new(Identities.Sam));
        return icr!.PeerKeyStore;
    }

    private static DriveGrant AppGrantOn(PeerKeyStore store, Guid appId, Guid circleId, TargetDrive drive) =>
        store.AppGrants[appId][circleId].KeyStoreKeyEncryptedDriveGrants.Single(g => g.PermissionedDrive.Drive == drive);

    private static async Task GrantSamAsync(OwnerSession frodo, OwnerSession sam, Guid circleId)
    {
        var grant = await frodo.Connections.GrantCircle(circleId, sam.Identity);
        Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK), "arrange: granting Sam failed");
    }

    /// <summary>An app that owns a drive and holds every permission on it.</summary>
    private static async Task<(AppSession App, TargetDrive Drive)> AppOwningADriveAsync(OwnerSession owner)
    {
        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "the app's own", allowAnonymousReads: false);
        var app = await AppSession.SetupAsync(owner, drive, DrivePermission.All, [], knownAppId: appId);
        await HandDriveToAppAsync(owner, drive, appId);
        return (app, drive);
    }

    private static async Task HandDriveToAppAsync(OwnerSession owner, TargetDrive drive, Guid appId)
    {
        var handOver = await owner.RefitFor<IRefitDriveManagement>().SetDriveOwningApp(new SetDriveOwningAppRequest
        {
            TargetDrive = drive, AppId = appId, DriveSlug = TestSlug.New(), DriveTypeSlug = TestSlug.DriveType
        });
        Assert.That(handOver.IsSuccessStatusCode, Is.True, $"arrange: handing the drive to the app failed: {handOver.StatusCode}");
    }

    private static async Task<Guid> AppCreatesCircleAsync(AppSession app, TargetDrive drive, DrivePermission permission)
    {
        var create = await app.RefitFor<IConnectionNetworkHttpClientApiV2>().CreateCircle(new CreateAppCircleRequest
        {
            Name = $"{Guid.NewGuid():N} the app's",
            DriveGrants = [AppCircles.On(drive, permission)]
        });
        Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"arrange: the app's create failed: {create.Error?.Content}");
        return create.Content;
    }

    private static async Task<CircleDefinition> WithGrantAsync(OwnerSession owner, Guid circleId, TargetDrive drive,
        DrivePermission permission)
    {
        var def = await owner.Admin.GetCircleDefinition(circleId);
        def.DriveGrants = [AppCircles.On(drive, permission)];
        return def;
    }

    private static async Task<Odin.Services.Apps.SharedSecretEncryptedFileHeader?> QueryByGtid(
        OwnerSession session, TargetDrive drive, Guid gtid)
    {
        var q = await session.Drives.Reader.GetBatchAsync(drive.Alias, new QueryBatchRequest
        {
            QueryParams = new FileQueryParamsV1 { GlobalTransitId = new[] { gtid } },
            ResultOptionsRequest = new QueryBatchResultOptionsRequest { MaxRecords = 10, IncludeMetadataHeader = true }
        });
        Assert.That(q.IsSuccessStatusCode, Is.True, $"query failed: {q.StatusCode}");
        return q.Content!.SearchResults.SingleOrDefault();
    }
}
