#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Hosting.Tests;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Hosting.Controllers.OwnerToken.AppManagement;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Apps;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;

namespace Odin.Hosting.Tests.V2.Ported.Connections.CircleMembership;

/// <summary>
/// An older identity's Chat can add a reviewed contact to Friends and to Emergency Location Access.
/// </summary>
/// <remarks>
/// Chat owns neither -- Friends is the Contacts app's, Emergency Location Access the Location app's -- so
/// ownership alone would refuse it.  It gets in through <see cref="PermissionKeys.ManageCircleMembership"/>,
/// which stays in Chat's default registration, and it can supply what both circles grant because an older
/// identity's Chat still reads the ProfileDrive and the LocationDrive (<c>V2Fixture.SetAppDriveGrantsAsync</c>).
/// </remarks>
[TestFixture]
public class ChatAddsToBuiltinCirclesTests : V2Fixture
{
    /// <summary>
    /// The identities stand for ones made before the Chat drive was created Private (#2418): each keeps the Server Share
    /// Chat drive setup made, with the Chat circle and the Chat app's registration.
    /// </summary>
    protected override bool IdentitiesHaveAnOlderIdentitysChatDrive => true;

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    [Test]
    public async Task ChatsDefaultRegistrationHoldsManageCircleMembership()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);

        var chat = (await frodo.RefitFor<IRefitOwnerAppRegistration>()
            .GetRegisteredApp(new GetAppRequest { AppId = ChatApp.AppId })).Content;

        Assert.That(chat, Is.Not.Null, "precondition: the Chat app should be provisioned");
        Assert.That(chat!.Grant.PermissionSet.Keys, Does.Contain(PermissionKeys.ManageCircleMembership));
    }

    [TestCase("Friends", false, TestName = "ChatAddsAReviewedContact_ToFriends")]
    [TestCase("Emergency Location Access", false, TestName = "ChatAddsAReviewedContact_ToEmergencyLocationAccess_OnAPrivateDrive")]
    [TestCase("Emergency Location Access", true, TestName = "ChatAddsAReviewedContact_ToEmergencyLocationAccess_OnAServerShareDrive")]
    public async Task ChatAddsAReviewedContact(string circleName, bool serverShareLocationDrive)
    {
        var circle = PlatformApps.AllCircles.Single(c => c.Name == circleName);
        Assert.That(circle.AppId, Is.Not.EqualTo(ChatApp.AppId), "precondition: Chat must not own the circle");

        // Location's drive private, made by the browser at the owner's first password login with Emergency Location
        // Access, or Server Share, as the oldest identities have it.  Either way Chat holds what an older identity's does
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        if (serverShareLocationDrive)
        {
            await GiveTheDrivesAnOlderIdentityHasAsync(frodo, LocationApp.AppId);
        }
        else
        {
            await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        }

        await SetAppDriveGrantsAsync(frodo, ChatApp.AppId, (ContactsApp.ProfileDrive, DrivePermission.Read),
            (LocationApp.LocationDrive, DrivePermission.ReadWrite));
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var review = await new V2ConnectionNetworkClient(frodo.Identity, frodo.Factory).MarkReviewedAsync(sam.Identity);
        Assert.That(review.IsSuccessStatusCode, Is.True, $"arrange: review failed: {review.StatusCode}");

        var chat = await AppSession.ForRegisteredAppAsync(frodo, ChatApp.AppId);
        var add = await new V2ConnectionNetworkClient(chat.Identity, chat.Factory).GrantCircleAsync(circle.Id.Value, sam.Identity);

        Assert.That(add.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"Chat could not add to {circleName}: {add.StatusCode}");
        Assert.That(await IsInCircleAsync(frodo, sam.Identity, circle), Is.True,
            $"Sam should be in {circleName}, as a grant or a deposit awaiting the owner");
    }

    [Test]
    public async Task ANewIdentitysChat_CantAddAReviewedContactToFriends()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var review = await new V2ConnectionNetworkClient(frodo.Identity, frodo.Factory).MarkReviewedAsync(sam.Identity);
        Assert.That(review.IsSuccessStatusCode, Is.True, $"arrange: review failed: {review.StatusCode}");

        var chat = await AppSession.ForRegisteredAppAsync(frodo, ChatApp.AppId);
        var friends = PlatformApps.AllCircles.Single(c => c.Name == "Friends");
        var add = await new V2ConnectionNetworkClient(chat.Identity, chat.Factory).GrantCircleAsync(friends.Id.Value, sam.Identity);

        Assert.That(add.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden),
            $"Friends grants the Profile drive, which a new identity's Chat doesn't hold: {add.Error?.Content}");
        Assert.That(TestUtils.ParseProblemDetails(add.Error!), Is.EqualTo(OdinClientErrorCode.CannotSourceDriveStorageKeyForGrant),
            add.Error?.Content);
        Assert.That(await IsInCircleAsync(frodo, sam.Identity, friends), Is.False);
    }

    [Test]
    public async Task ANewIdentitysChat_BulkAddToFriendsSaysWhy()
    {
        // The bulk add skips the contact with the code the single add's 403 carries, not a generic one
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var review = await new V2ConnectionNetworkClient(frodo.Identity, frodo.Factory).MarkReviewedAsync(sam.Identity);
        Assert.That(review.IsSuccessStatusCode, Is.True, $"arrange: review failed: {review.StatusCode}");

        var chat = await AppSession.ForRegisteredAppAsync(frodo, ChatApp.AppId);
        var friends = PlatformApps.AllCircles.Single(c => c.Name == "Friends");
        var many = await new V2ConnectionNetworkClient(chat.Identity, chat.Factory)
            .GrantCircleToManyAsync(friends.Id.Value, [sam.Identity]);

        Assert.That(many.StatusCode, Is.EqualTo(HttpStatusCode.OK), many.Error?.Content);
        var outcome = many.Content!.Outcomes.Single();
        Assert.That((outcome.Kind, outcome.ErrorCode),
            Is.EqualTo((EnrollmentOutcomeKind.Skipped, (OdinClientErrorCode?)OdinClientErrorCode.CannotSourceDriveStorageKeyForGrant)));
        Assert.That(await IsInCircleAsync(frodo, sam.Identity, friends), Is.False);
    }

    [Test]
    public async Task ChatsBulkAddToAnOwnerCircle_IsSkippedWithTheGenericCode()
    {
        // The refusal for an app adding to an owner-console circle carries no code, so the skip falls back to
        // unhandledScenario: never null, which would read as "already holds the circle"
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var review = await new V2ConnectionNetworkClient(frodo.Identity, frodo.Factory).MarkReviewedAsync(sam.Identity);
        Assert.That(review.IsSuccessStatusCode, Is.True, $"arrange: review failed: {review.StatusCode}");

        var ownerCircle = Guid.NewGuid();
        var created = await frodo.Admin.CreateCircle(ownerCircle, "the owner's own",
            new PermissionSetGrantRequest { Drives = [AppCircles.WriteOn(ChatApp.ChatDrive)] });
        Assert.That(created.IsSuccessStatusCode, Is.True, $"arrange: {created.StatusCode}");

        var chat = await AppSession.ForRegisteredAppAsync(frodo, ChatApp.AppId);
        var many = await new V2ConnectionNetworkClient(chat.Identity, chat.Factory).GrantCircleToManyAsync(ownerCircle, [sam.Identity]);

        Assert.That(many.StatusCode, Is.EqualTo(HttpStatusCode.OK), many.Error?.Content);
        var outcome = many.Content!.Outcomes.Single();
        Assert.That((outcome.Kind, outcome.ErrorCode),
            Is.EqualTo((EnrollmentOutcomeKind.Skipped, (OdinClientErrorCode?)OdinClientErrorCode.UnhandledScenario)));
    }

    private async Task<bool> IsInCircleAsync(OwnerSession owner, OdinId member, CircleDefinition circle)
    {
        var icr = await Host.GetTenantScope(owner.Identity.DomainName).Resolve<CircleNetworkStorage>().GetAsync(member);
        Assert.That(icr, Is.Not.Null);
        return icr!.PeerKeyStore.CircleGrants.ContainsKey(circle.Id) ||
               icr.PeerKeyStore.DepositedGrants.Any(d => d.CircleId == circle.Id);
    }
}
