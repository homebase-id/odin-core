using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Controllers;
using Odin.Hosting.Controllers.Base.Transit;
using Odin.Hosting.Tests._Universal.AppNotifications;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Services.AppNotifications.WebSocket;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.DataSubscription.Follower;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.FileSystem.Base.Update;

namespace Odin.Hosting.Tests._Universal.Feed;

/// <summary>
/// LocalAppMetadata never leaves the identity (#2187): not in a feed push to a follower (the follower's socket would
/// show it, though its database never stores it), and not in a peer's query of the post, which is also what a
/// follower's catch-up sync reads.
/// </summary>
public class FeedLocalAppDataTests
{
    private WebScaffold _scaffold;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        string folder = MethodBase.GetCurrentMethod()!.DeclaringType!.Name;
        _scaffold = new WebScaffold(folder);
        _scaffold.RunBeforeAnyTests(testIdentities: [TestIdentities.Frodo, TestIdentities.Samwise, TestIdentities.Merry]);
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _scaffold.RunAfterAnyTests();
    }

    [SetUp]
    public void Setup()
    {
        _scaffold.ClearAssertLogEventsAction();
        _scaffold.ClearLogEvents();
    }

    [TearDown]
    public void TearDown()
    {
        _scaffold.AssertLogEvents();
    }

    [Test]
    public async Task FollowerAndPeerQuery_GetNoLocalAppDataOfThePost()
    {
        var frodo = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Frodo);
        var sam = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Samwise);

        var channel = new TargetDrive
        {
            Alias = Guid.NewGuid(),
            Type = SystemDriveConstants.ChannelDriveType
        };

        var createDrive = await frodo.DriveManager.CreateDrive(channel, "Local app data channel", "", allowAnonymousReads: false,
            allowSubscriptions: true);
        Assert.That(createDrive.IsSuccessStatusCode, Is.True);

        var readersCircleId = Guid.NewGuid();
        await frodo.Network.CreateCircle(readersCircleId, "Readers", UnencryptedFeedAclTests.ReadGrant(channel));
        await UnencryptedFeedAclTests.Connect(frodo, sam, readersCircleId);
        await sam.Follower.FollowIdentity(frodo.OdinId, FollowerNotificationType.AllNotifications);

        var samsSocket = new ReactionNotificationSocketHandler();
        try
        {
            const string localContent = "frodo's own note";
            var metadata = SampleMetadataData.Create(fileType: 100, acl: AccessControlList.Authenticated, allowDistribution: true);
            var upload = await frodo.DriveRedux.UploadNewMetadata(channel, metadata);
            Assert.That(upload.IsSuccessStatusCode, Is.True);
            var post = upload.Content.File;
            var gtid = upload.Content.GlobalTransitIdFileIdentifier.GlobalTransitId;
            await frodo.DriveRedux.WaitForFeedOutboxDistribution(channel);
            await sam.DriveRedux.ProcessInbox(FeedApp.FeedDrive);
            await samsSocket.ConnectAsync(sam, FeedApp.FeedDrive);

            var setLocal = await frodo.DriveRedux.UpdateLocalAppMetadataContent(new UpdateLocalMetadataContentRequest
            {
                File = post,
                LocalVersionTag = Guid.Empty,
                Content = localContent
            });
            Assert.That(setLocal.IsSuccessStatusCode, Is.True);

            // An edit pushes the post again, now that its header carries Frodo's local app data
            var edit = await frodo.DriveRedux.UpdateExistingMetadata(post, upload.Content.NewVersionTag, metadata);
            Assert.That(edit.IsSuccessStatusCode, Is.True);
            await frodo.DriveRedux.WaitForFeedOutboxDistribution(channel);

            var pushed = await samsSocket.WaitForNotification(ClientNotificationType.FileModified, gtid, TimeSpan.FromSeconds(30));
            Assert.That(pushed, Is.Not.Null, "the edit's push reached the follower's feed");
            AssertNoLocalAppDataFromFrodo(pushed.Header.FileMetadata, "the follower's socket event for the push");

            var ownersCopy = await frodo.DriveRedux.GetFileHeader(post);
            Assert.That(ownersCopy.Content.FileMetadata.LocalAppData?.Content, Is.EqualTo(localContent),
                "the owner still sees their own local app data");

            await sam.DriveRedux.ProcessInbox(FeedApp.FeedDrive);
            var feed = await sam.DriveRedux.QueryByGlobalTransitId(new GlobalTransitIdFileIdentifier
            {
                GlobalTransitId = gtid,
                TargetDrive = FeedApp.FeedDrive
            });
            Assert.That(feed.IsSuccessStatusCode, Is.True);
            var followersCopy = feed.Content.SearchResults.Single();
            Assert.That(followersCopy.FileMetadata.AppData.Content, Is.EqualTo(metadata.AppData.Content));
            AssertNoLocalAppDataFromFrodo(followersCopy.FileMetadata, "the follower's feed copy");

            var peerHeader = await sam.PeerQuery.GetFileHeader(new TransitExternalFileIdentifier
            {
                OdinId = frodo.OdinId,
                File = post
            });
            Assert.That(peerHeader.IsSuccessStatusCode, Is.True);
            AssertNoLocalAppDataFromFrodo(peerHeader.Content.FileMetadata, "a peer's query of the post");

            var peerRefs = await sam.PeerQuery.GetBatch(new PeerQueryBatchRequest
            {
                OdinId = frodo.OdinId,
                QueryParams = new FileQueryParamsV1 { TargetDrive = channel, GlobalTransitId = [gtid] },
                ResultOptionsRequest = new QueryBatchResultOptionsRequest { MaxRecords = 10, ResultShape = FileResultShape.Minimal }
            });
            Assert.That(peerRefs.IsSuccessStatusCode, Is.True);
            var peerRef = peerRefs.Content.FileRefs?.SingleOrDefault();
            Assert.That(peerRef, Is.Not.Null, "a peer's minimal query finds the post");
            Assert.That(peerRef!.LocalVersionTag, Is.Null, "a peer's minimal query of the post carries Frodo's local version tag");
        }
        finally
        {
            await samsSocket.DisconnectAsync();
            await sam.Follower.UnfollowIdentity(frodo.OdinId);
            await frodo.Connections.DisconnectFrom(sam.OdinId);
            await sam.Connections.DisconnectFrom(frodo.OdinId);
        }
    }

    [Test]
    public async Task UnconnectedPeerQuery_GetsNoLocalAppDataOfAPublicPost()
    {
        // Merry isn't connected to Frodo, so his server queries without a token of Frodo's: the public-transit scheme,
        // as an unconnected follower's catch-up sync does
        var frodo = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Frodo);
        var merry = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Merry);

        var channel = new TargetDrive
        {
            Alias = Guid.NewGuid(),
            Type = SystemDriveConstants.ChannelDriveType
        };

        var createDrive = await frodo.DriveManager.CreateDrive(channel, "Public local app data channel", "", allowAnonymousReads: true,
            allowSubscriptions: true);
        Assert.That(createDrive.IsSuccessStatusCode, Is.True);

        var metadata = SampleMetadataData.Create(fileType: 100, acl: AccessControlList.Anonymous);
        var upload = await frodo.DriveRedux.UploadNewMetadata(channel, metadata);
        Assert.That(upload.IsSuccessStatusCode, Is.True);
        var post = upload.Content.File;

        var setLocal = await frodo.DriveRedux.UpdateLocalAppMetadataContent(new UpdateLocalMetadataContentRequest
        {
            File = post,
            LocalVersionTag = Guid.Empty,
            Content = "frodo's own note"
        });
        Assert.That(setLocal.IsSuccessStatusCode, Is.True);

        var peerHeader = await merry.PeerQuery.GetFileHeader(new TransitExternalFileIdentifier
        {
            OdinId = frodo.OdinId,
            File = post
        });
        Assert.That(peerHeader.IsSuccessStatusCode, Is.True, peerHeader.StatusCode.ToString());
        AssertNoLocalAppDataFromFrodo(peerHeader.Content.FileMetadata, "an unconnected peer's query of the post");

        var peerRefs = await merry.PeerQuery.GetBatch(new PeerQueryBatchRequest
        {
            OdinId = frodo.OdinId,
            QueryParams = new FileQueryParamsV1
            {
                TargetDrive = channel,
                GlobalTransitId = [upload.Content.GlobalTransitIdFileIdentifier.GlobalTransitId]
            },
            ResultOptionsRequest = new QueryBatchResultOptionsRequest { MaxRecords = 10, ResultShape = FileResultShape.Minimal }
        });
        Assert.That(peerRefs.IsSuccessStatusCode, Is.True);
        var peerRef = peerRefs.Content.FileRefs?.SingleOrDefault();
        Assert.That(peerRef, Is.Not.Null, "an unconnected peer's minimal query finds the post");
        Assert.That(peerRef!.LocalVersionTag, Is.Null, "an unconnected peer's minimal query carries Frodo's local version tag");
    }

    private static void AssertNoLocalAppDataFromFrodo(ClientFileMetadata metadata, string what)
    {
        Assert.That(metadata.LocalAppData?.Content, Is.Null, $"{what} carries Frodo's local app data");
        Assert.That(metadata.LocalAppData?.VersionTag ?? Guid.Empty, Is.EqualTo(Guid.Empty), $"{what} carries Frodo's local version tag");
    }
}
