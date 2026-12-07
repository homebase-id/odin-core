using System;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps.Platform;
using Odin.Services.Drives;

namespace Odin.Hosting.Tests.V2.Ported.DataSubscription;

/// <summary>
/// A feed channel is a drive the feed app owns, not a drive of the channel type: the owner decides whether a
/// post reaches followers, and the type is never asked.
/// </summary>
[TestFixture]
public class FeedChannelIsTheFeedAppsDriveTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    [Test]
    public async Task A_FeedAppDrive_OfAnyType_ReachesFollowers_AndAChannelTypedDriveAnotherAppOwns_DoesNot()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);

        var feedAppDrive = await CreateDriveWithSubscriptionsAsync(frodo, TargetDrive.NewTargetDrive(), FeedApp.AppId);
        var otherAppsChannel = await CreateDriveWithSubscriptionsAsync(frodo,
            TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType), OwnerConsoleApp.AppId);
        await DataSubscriptionScenario.FollowAsync(sam, frodo);

        // Both posted in the same pass, so the one that arrives shows the follow, the outbox and the inbox all worked
        const int feedAppFileType = 2091;
        const int otherAppFileType = 2092;
        await DataSubscriptionScenario.UploadStandardUnencryptedFileToChannelAsync(frodo, feedAppDrive, "a post", feedAppFileType);
        await DataSubscriptionScenario.UploadStandardUnencryptedFileToChannelAsync(frodo, otherAppsChannel, "a post", otherAppFileType);
        await frodo.Sync.DrainOutboxAsync();
        await sam.Sync.ProcessInboxAsync(FeedApp.FeedDrive);

        var fromFeedApp = await DataSubscriptionScenario.QueryBatchAsync(sam, DataSubscriptionScenario.FeedQueryByFileType(feedAppFileType));
        var fromOtherApp = await DataSubscriptionScenario.QueryBatchAsync(sam, DataSubscriptionScenario.FeedQueryByFileType(otherAppFileType));
        Assert.That(fromFeedApp.Count, Is.EqualTo(1), "a feed app drive is a channel whatever its type");
        Assert.That(fromOtherApp.Count, Is.EqualTo(0), "the channel type alone does not make a drive a channel");
    }

    private static async Task<TargetDrive> CreateDriveWithSubscriptionsAsync(OwnerSession owner, TargetDrive drive, Guid appId)
    {
        await owner.Admin.CreateDrive(drive, "A drive with subscriptions", allowAnonymousReads: false, ownerOnly: false,
            allowSubscriptions: true, appId: appId);
        return drive;
    }
}
