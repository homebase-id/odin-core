using System;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps;
using Odin.Services.Drives;

namespace Odin.Hosting.Tests.V2.Ported.DataSubscription;

/// <summary>
/// A feed channel is a drive the feed app owns, not a drive of the channel type (#2009): the owner decides whether a
/// post reaches followers, and the type is never asked.
/// </summary>
[TestFixture]
public class FeedChannelIsTheFeedAppsDriveTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    [Test]
    public async Task A_FeedAppDrive_OfAnyType_ReachesFollowers()
    {
        var count = await PostAndCountOnFollowersFeedAsync(TargetDrive.NewTargetDrive(), SystemAppConstants.FeedAppId);
        Assert.That(count, Is.EqualTo(1), "a feed app drive is a channel whatever its type");
    }

    [Test]
    public async Task A_ChannelTypedDrive_NotOwnedByTheFeedApp_DoesNotReachFollowers()
    {
        var count = await PostAndCountOnFollowersFeedAsync(TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType),
            SystemAppConstants.OwnerConsoleAppId);
        Assert.That(count, Is.EqualTo(0), "the channel type alone does not make a drive a channel");
    }

    private async Task<int> PostAndCountOnFollowersFeedAsync(TargetDrive drive, Guid appId)
    {
        const int fileType = 2091;
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);

        await frodo.Admin.CreateDrive(drive, "A drive with subscriptions", allowAnonymousReads: false, ownerOnly: false,
            allowSubscriptions: true, appId: appId);
        await DataSubscriptionScenario.FollowAsync(sam, frodo);

        await DataSubscriptionScenario.UploadStandardUnencryptedFileToChannelAsync(frodo, drive, "a post", fileType);
        await frodo.Sync.DrainOutboxAsync();
        await sam.Sync.ProcessInboxAsync(WellKnownAppDrives.FeedDrive);

        var onFeed = await DataSubscriptionScenario.QueryBatchAsync(sam, DataSubscriptionScenario.FeedQueryByFileType(fileType));
        return onFeed.Count;
    }
}
