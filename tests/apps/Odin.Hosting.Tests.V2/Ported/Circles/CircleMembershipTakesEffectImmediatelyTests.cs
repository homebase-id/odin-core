#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Controllers.Base.Transit;
using Odin.Hosting.Tests._Universal.ApiClient.Peer.Query;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Membership.Circles;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Contacts;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Profile;
using Odin.Services.Apps.Platform;

namespace Odin.Hosting.Tests.V2.Ported.Circles;

/// <summary>
/// A change to who is in a circle applies to the member's very next call, not when their cached permission
/// context happens to expire.
/// </summary>
/// <remarks>
/// Peer permission contexts are cached by token for up to an hour.  Before the cache was reset on a single add,
/// a bulk add, a revoke, a completed queued enrollment, a disable or an enable (#2054), a member removed from a
/// circle (or of a disabled one) kept reading what it shared for that long, and one added after a recent call (or
/// to a circle enabled since) did not see the circle.
/// </remarks>
[TestFixture]
public class CircleMembershipTakesEffectImmediatelyTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    [Test]
    public async Task ARemovedMember_LosesWhatTheCircleShared_OnTheirNextCall()
    {
        var (frodo, sam, circleId, fileType, uniqueId) = await ArrangeAsync();
        var grant = await frodo.Connections.GrantCircle(circleId, sam.Identity);
        Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"arrange: grant failed: {grant.StatusCode}");

        Assert.That(await SamSeesItAsync(sam, frodo, fileType, uniqueId), Is.True, "precondition: a member sees the card");

        var revoke = await frodo.Connections.RevokeCircle(circleId, sam.Identity);
        Assert.That(revoke.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"revoke failed: {revoke.StatusCode}");

        Assert.That(await SamSeesItAsync(sam, frodo, fileType, uniqueId), Is.False,
            "removed from the circle, Sam must not see what it shares on his very next call");
    }

    [Test]
    public async Task AnAddedMember_GetsWhatTheCircleShares_OnTheirNextCall()
    {
        var (frodo, sam, circleId, fileType, uniqueId) = await ArrangeAsync();

        // Sam calls first, so his context is cached without the circle.
        Assert.That(await SamSeesItAsync(sam, frodo, fileType, uniqueId), Is.False, "precondition: not a member yet");

        var grant = await frodo.Connections.GrantCircle(circleId, sam.Identity);
        Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"grant failed: {grant.StatusCode}");

        Assert.That(await SamSeesItAsync(sam, frodo, fileType, uniqueId), Is.True,
            "added to the circle, Sam must see what it shares on his very next call");
    }

    [Test]
    public async Task APendingEnrollment_CompletedLater_TakesEffectOnTheMembersNextCall()
    {
        // The circle belongs to an app, as a queued enrollment's circle does: it is another app's circle a
        // reviewing client could not grant.
        var (frodo, sam, circleId, fileType, uniqueId) = await ArrangeAsync(appOwned: true);

        // A review from an app that cannot source ProfileDrive's key queues the enrollment instead of making it.
        var reviewerDrive = TargetDrive.NewTargetDrive();
        await frodo.Admin.CreateDrive(reviewerDrive, $"reviewerDrive-{Guid.NewGuid():N}", allowAnonymousReads: false);
        var reviewer = await AppSession.SetupAsync(frodo, reviewerDrive, DrivePermission.Read,
            permissionKeys: [PermissionKeys.ManageCircleMembership]);
        var review = await new V2ConnectionNetworkClient(reviewer.Identity, reviewer.Factory)
            .MarkReviewedAsync(sam.Identity, [circleId]);
        Assert.That(review.IsSuccessStatusCode, Is.True, $"arrange: review failed: {review.StatusCode}");

        // Sam calls while the enrollment is still queued, so his context is cached without the circle.
        Assert.That(await SamSeesItAsync(sam, frodo, fileType, uniqueId), Is.False, "precondition: only queued so far");

        var process = await new V2ConnectionNetworkClient(frodo.Identity, frodo.Factory).ProcessPendingEnrollmentsAsync();
        Assert.That(process.IsSuccessStatusCode, Is.True, $"process failed: {process.StatusCode}");
        Assert.That(process.Content!.EnrollmentsCompleted, Is.EqualTo(1), "precondition: the queued enrollment completes");

        Assert.That(await SamSeesItAsync(sam, frodo, fileType, uniqueId), Is.True,
            "once his queued enrollment completes, Sam must see what the circle shares on his very next call");
    }

    [Test]
    public async Task DisablingTheCircle_EndsWhatItShared_OnTheMembersNextCall()
    {
        var (frodo, sam, circleId, fileType, uniqueId) = await ArrangeAsync();
        var grant = await frodo.Connections.GrantCircle(circleId, sam.Identity);
        Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"arrange: grant failed: {grant.StatusCode}");

        // Sam calls first, so his context is cached with the circle in it
        Assert.That(await SamSeesItAsync(sam, frodo, fileType, uniqueId), Is.True, "precondition: a member sees the card");

        var disable = await frodo.RefitFor<IRefitOwnerCircleDefinition>().DisableCircleDefinition(circleId);
        Assert.That(disable.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"disable failed: {disable.StatusCode}");

        Assert.That(await SamSeesItAsync(sam, frodo, fileType, uniqueId), Is.False,
            "a disabled circle grants nothing: Sam must not see what it shares on his very next call (#2054)");
    }

    [Test]
    public async Task EnablingTheCircle_ReturnsWhatItShares_OnTheMembersNextCall()
    {
        var (frodo, sam, circleId, fileType, uniqueId) = await ArrangeAsync();
        var grant = await frodo.Connections.GrantCircle(circleId, sam.Identity);
        Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"arrange: grant failed: {grant.StatusCode}");
        var disable = await frodo.RefitFor<IRefitOwnerCircleDefinition>().DisableCircleDefinition(circleId);
        Assert.That(disable.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"arrange: disable failed: {disable.StatusCode}");

        // Sam calls while it is disabled, so his context is cached without the circle
        Assert.That(await SamSeesItAsync(sam, frodo, fileType, uniqueId), Is.False, "precondition: disabled, it grants nothing");

        var enable = await frodo.RefitFor<IRefitOwnerCircleDefinition>().EnableCircleDefinition(circleId);
        Assert.That(enable.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"enable failed: {enable.StatusCode}");

        Assert.That(await SamSeesItAsync(sam, frodo, fileType, uniqueId), Is.True,
            "enabled again, Sam must see what the circle shares on his very next call (#2054)");
    }

    /// <summary>
    /// Frodo and a reviewed Sam, a circle granting ProfileDrive Read (owned by an app when
    /// <paramref name="appOwned"/>), and a card shared only with it.
    /// </summary>
    private async Task<(OwnerSession Frodo, OwnerSession Sam, Guid CircleId, int FileType, Guid UniqueId)> ArrangeAsync(
        bool appOwned = false)
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var review = await new V2ConnectionNetworkClient(frodo.Identity, frodo.Factory).MarkReviewedAsync(sam.Identity);
        Assert.That(review.IsSuccessStatusCode, Is.True, $"arrange: review failed: {review.StatusCode}");

        Guid? owningAppId = appOwned
            ? (await AppSession.SetupAsync(frodo, ContactsApp.ProfileDrive, DrivePermission.Read)).AppId
            : null;

        var circleId = Guid.NewGuid();
        await frodo.Admin.CreateCircle(circleId, "close friends", new PermissionSetGrantRequest
        {
            Drives =
            [
                new DriveGrantRequest
                {
                    PermissionedDrive = new PermissionedDrive { Drive = ContactsApp.ProfileDrive, Permission = DrivePermission.Read }
                }
            ]
        }, appId: owningAppId);

        var attribute = await new V2ProfileClient(frodo.Identity, frodo.Factory).SetAttributeAsync(new SetProfileAttributeRequest
        {
            Type = BuiltInProfileAttributes.ProfileCard,
            Priority = 0,
            Visibility = ProfileAttributeVisibility.Connected,
            CircleIds = [circleId],
            Data = new Dictionary<string, object> { ["design"] = "poster" }
        });
        Assert.That(attribute.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"arrange: setting the attribute failed: {attribute.StatusCode}");
        var uniqueId = attribute.Content!.Id;
        var fileType = (await new DriveReaderV2Client(frodo.Identity, frodo.Factory)
            .GetFileHeaderByUniqueIdAsync(uniqueId, ContactsApp.ProfileDrive.Alias)).Content!.FileMetadata.AppData.FileType;

        return (frodo, sam, circleId, fileType, uniqueId);
    }

    private static async Task<bool> SamSeesItAsync(OwnerSession sam, OwnerSession frodo, int fileType, Guid uniqueId)
    {
        var response = await sam.RefitFor<IUniversalRefitPeerQuery>().GetBatch(new PeerQueryBatchRequest
        {
            OdinId = frodo.Identity,
            QueryParams = new FileQueryParamsV1 { TargetDrive = ContactsApp.ProfileDrive, FileType = [fileType] },
            ResultOptionsRequest = QueryBatchResultOptionsRequest.Default
        });
        Assert.That(response.IsSuccessStatusCode, Is.True, $"peer query failed: {response.StatusCode}");
        return response.Content!.SearchResults.Any(h => h.FileMetadata.AppData.UniqueId == uniqueId);
    }
}
