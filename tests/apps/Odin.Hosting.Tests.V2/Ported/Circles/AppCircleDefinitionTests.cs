using Odin.Test.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Util;
using Odin.Hosting.Controllers.Base.Membership.Connections;
using Odin.Hosting.Controllers.OwnerToken.Drive;
using Odin.Hosting.Controllers.OwnerToken.Membership.Circles;
using Odin.Hosting.Tests.AppAPI.ApiClient.Membership.CircleMembership;
using Odin.Hosting.Tests.AppAPI.ApiClient.Membership.Circles;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Membership.CircleMembership;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Membership.Circles;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests._Universal.ApiClient.Owner.DriveManagement;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Membership.CircleMembership;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;

namespace Odin.Hosting.Tests.V2.Ported.Circles;

/// <summary>
/// Port of <c>AppAPI/Membership/AppCircleDefinitionTests</c>. What an app may do with circles: read
/// definitions and members when it holds <c>ReadCircleMembership</c>; enable, disable, delete or update a
/// circle it owns, which needs no permission key (issues #1760, #2243); and nothing else — no V1 create,
/// no changing a circle it does not own, and no peek at the system circle's members.
/// </summary>
/// <remarks>
/// The app caller is an <see cref="AppSession"/>; the two app-side Refit surfaces the V1
/// <c>AppApiClient</c> wrapped (<see cref="IAppCircleDefinitionClient"/> and
/// <see cref="ICircleMembershipAppHttpClient"/>) are reached directly through
/// <c>app.RefitFor&lt;T&gt;()</c>. Both declare absolute <c>/api/apps/v1/...</c> paths, so they need no
/// base-path rewriting.
/// <para>
/// <c>_scaffold.Scenarios.CreateConnectedHobbits</c> becomes <see cref="PeerFlow.ConnectAllAsync"/>,
/// run once from <see cref="WarmTenantBaselineAsync"/> rather than per test — the mesh is connections,
/// circles and drives, all of which the baseline snapshot carries, so eighteen handshakes become six.
/// The original read the acting identity's mesh circle off the <c>ScenarioContext</c> that helper
/// returned; <c>ConnectAllAsync</c> generates the circle ids internally and returns nothing, so
/// <see cref="MeshCircleIdAsync"/> reads it back instead, identified by the drive it grants —
/// <see cref="HobbitMeshDrive"/>, which nothing else here creates, so exactly one circle can grant it.
/// (Counting circles would not do: a freshly initialised tenant already carries thirteen the app tree
/// declares.) The original also registered an
/// app per hobbit inside that helper; these three tests register their own app afterwards and never
/// touch the helper's, so that step is dropped.
/// </para>
/// <para>
/// Every hobbit test ended with <c>Scenarios.DisconnectHobbits()</c>, pure lifecycle restoration now
/// owned by per-test reset, so dropped.
/// </para>
/// <para>
/// The original pinned Frodo / Pippin / Merry per test purely because <c>WebScaffold</c> shared
/// identities process-wide. None of the assertions read which identity is acting, so every test runs
/// as the fixture default; <c>HostIdentities</c> lists four because the baked-in mesh spans all four.
/// </para>
/// <para>
/// Carried, unchanged: <see cref="AppFailsGetCircleDefinitionListWithoutReadCircleMembershipPermission"/>
/// creates three circles it never looks at again — the app is refused before any list is built, so
/// the arrange is inert. Left as found.
/// </para>
/// <para>
/// No <c>SetupCallerWithOwner</c> is used (the app is built by <see cref="CreateAppAndClient"/> after
/// its drive exists, exactly as the original did), so its ordering caveat does not apply.
/// </para>
/// </remarks>
[TestFixture]
public class AppCircleDefinitionTests : V2Fixture
{
    protected override string[] HostIdentities =>
        [Identities.Frodo, Identities.Sam, Identities.Merry, Identities.Pippin];

    [Test]
    public async Task AppCanGetCircleMembers()
    {
        var owner = await LoginAsOwner();
        var meshCircleId = await MeshCircleIdAsync(owner);

        var appClient = await CreateAppAndClient(owner, PermissionKeys.ReadCircleMembership);

        var response = await GetDomainsInCircle(appClient, meshCircleId);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var list = response.Content;
        Assert.That(list, Is.Not.Null);
        Assert.That(list.Count(cdr => cdr.Domain.DomainName == Identities.Sam), Is.EqualTo(1));
        Assert.That(list.Count(cdr => cdr.Domain.DomainName == Identities.Merry), Is.EqualTo(1));
        Assert.That(list.Count(cdr => cdr.Domain.DomainName == Identities.Pippin), Is.EqualTo(1));
    }

    [Test]
    public async Task AppFailsToGetCircleMembersWithoutReadCircleMembershipPermission()
    {
        var owner = await LoginAsOwner();
        var meshCircleId = await MeshCircleIdAsync(owner);

        var appClient = await CreateAppAndClient(owner, PermissionKeys.ReadConnections);

        var response = await GetDomainsInCircle(appClient, meshCircleId);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    /// <summary>
    /// An app may always see who is in its own circles; another app's need ReadCircleMembership.  Both member lists:
    /// the circle membership one and the V2 connections one.
    /// </summary>
    [Test]
    public async Task AppWithoutTheKeyGetsTheMembersOfItsOwnCircleOnly()
    {
        var owner = await LoginAsOwner();
        var (app, circleId, _) = await AppCircles.AppWithItsOwnCircleAsync(owner);
        await AppCircles.AddMemberAsync(app, circleId, Identities.Sam);

        var list = await GetDomainsInCircle(app, circleId);
        Assert.That(list.StatusCode, Is.EqualTo(HttpStatusCode.OK), list.Error?.Content);
        Assert.That(list.Content!.Select(m => m.Domain.DomainName), Is.EqualTo(new[] { Identities.Sam }));

        var members = await app.RefitFor<IConnectionNetworkHttpClientApiV2>().GetCircleMembers(circleId);
        Assert.That(members.StatusCode, Is.EqualTo(HttpStatusCode.OK), members.Error?.Content);
        Assert.That(members.Content!.Select(m => m.DomainName), Is.EqualTo(new[] { Identities.Sam }));

        var (other, _, _) = await AppCircles.AppWithItsOwnCircleAsync(owner);
        Assert.That((await GetDomainsInCircle(other, circleId)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await other.RefitFor<IConnectionNetworkHttpClientApiV2>().GetCircleMembers(circleId)).StatusCode,
            Is.EqualTo(HttpStatusCode.Forbidden));

        // Refused, not "not found": the answer doesn't tell an app without the key which circle ids exist
        Assert.That((await GetDomainsInCircle(other, Guid.NewGuid())).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task AppCanGetCircleDefinition()
    {
        var owner = await LoginAsOwner();
        var def = await CreateRandomCircle(owner);

        var appClient = await CreateAppAndClient(owner, PermissionKeys.ReadCircleMembership);

        var getDefinitionResponse = await appClient.RefitFor<IAppCircleDefinitionClient>()
            .GetCircleDefinition(def.Id.Value);
        Assert.That(getDefinitionResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(getDefinitionResponse.Content, Is.Not.Null);
        Assert.That(getDefinitionResponse.Content.Id, Is.EqualTo(def.Id));
        Assert.That(getDefinitionResponse.Content.Name, Is.EqualTo(def.Name));
    }

    [Test]
    public async Task AppFailsToGetCircleDefinitionWithoutReadCircleMembershipPermission()
    {
        var owner = await LoginAsOwner();
        var def = await CreateRandomCircle(owner);

        var appClient = await CreateAppAndClient(owner);

        var getDefinitionResponse = await appClient.RefitFor<IAppCircleDefinitionClient>()
            .GetCircleDefinition(def.Id.Value);
        Assert.That(getDefinitionResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task AppCanGetCircleDefinitionList()
    {
        var owner = await LoginAsOwner();

        // The circles belong to this app so the test holds whether or not the tenant has
        // HideOwnerCirclesFromApps on: with it on, an app is shown only app-owned circles
        // (CircleMembershipService.GetCircleDefinitions).
        var appId = Guid.NewGuid();
        var appClient = await CreateAppAndClient(owner, appId, PermissionKeys.ReadCircleMembership);

        var def1 = await CreateRandomCircle(owner, appId);
        var def2 = await CreateRandomCircle(owner, appId);
        var def3 = await CreateRandomCircle(owner, appId);

        var getDefinitionResponse = await appClient.RefitFor<IAppCircleDefinitionClient>().GetCircleDefinitions();
        Assert.That(getDefinitionResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(getDefinitionResponse.Content, Is.Not.Null);
        Assert.That(getDefinitionResponse.Content.Count(d => d.Id == def1.Id), Is.EqualTo(1));
        Assert.That(getDefinitionResponse.Content.Count(d => d.Id == def2.Id), Is.EqualTo(1));
        Assert.That(getDefinitionResponse.Content.Count(d => d.Id == def3.Id), Is.EqualTo(1));
    }

    [Test]
    public async Task AppFailsGetCircleDefinitionListWithoutReadCircleMembershipPermission()
    {
        var owner = await LoginAsOwner();

        var appClient = await CreateAppAndClient(owner);

        await CreateRandomCircle(owner);
        await CreateRandomCircle(owner);
        await CreateRandomCircle(owner);

        var getDefinitionResponse = await appClient.RefitFor<IAppCircleDefinitionClient>().GetCircleDefinitions();
        Assert.That(getDefinitionResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    /// <summary>
    /// The four write verbs the original spelled out as <c>AppFailsTo{Update,Delete,Disable,Enable}
    /// CircleDefinition</c>. Each was the same four lines — register an app holding
    /// <c>ReadCircleMembership</c>, create a circle, call one endpoint, expect Forbidden — so they are
    /// rows here; the row name is the original test's name, so a failure still points at it.
    /// </summary>
    public static IEnumerable<TestCaseData> ForbiddenCircleWrites()
    {
        yield return Row("AppFailsToUpdateCircleDefinition", (client, def) =>
        {
            def.Name = "another name";
            return client.UpdateCircleDefinition(def);
        });
        yield return Row("AppFailsToDeleteCircleDefinition", (client, def) => client.DeleteCircleDefinition(def.Id.Value));
        yield return Row("AppFailsToDisableCircleDefinition", (client, def) => client.DisableCircleDefinition(def.Id.Value));
        yield return Row("AppFailsToEnableCircleDefinition", (client, def) => client.EnableCircleDefinition(def.Id.Value));

        static TestCaseData Row(
            string name,
            Func<IAppCircleDefinitionClient, CircleDefinition, Task<Refit.ApiResponse<bool>>> call)
            => new TestCaseData(call).SetArgDisplayNames(name);
    }

    [Test, TestCaseSource(nameof(ForbiddenCircleWrites))]
    public async Task AppFailsToWriteCircleDefinition(
        Func<IAppCircleDefinitionClient, CircleDefinition, Task<Refit.ApiResponse<bool>>> call)
    {
        var owner = await LoginAsOwner();
        var appClient = await CreateAppAndClient(owner, PermissionKeys.ReadCircleMembership);
        var def1 = await CreateRandomCircle(owner);

        var response = await call(appClient.RefitFor<IAppCircleDefinitionClient>(), def1);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task AppCanDisableAndEnableItsOwnCircle()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();

        // No permission keys at all: owning the circle is the app's whole authority over it.
        var appClient = await CreateAppAndClient(owner, appId);
        var def = await CreateRandomCircle(owner, appId);
        var client = appClient.RefitFor<IAppCircleDefinitionClient>();

        var disableResponse = await client.DisableCircleDefinition(def.Id.Value);
        Assert.That(disableResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await owner.Admin.GetCircleDefinition(def.Id.Value)).Disabled, Is.True);

        var enableResponse = await client.EnableCircleDefinition(def.Id.Value);
        Assert.That(enableResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await owner.Admin.GetCircleDefinition(def.Id.Value)).Disabled, Is.False);
    }

    [Test]
    public async Task OwnerCanDisableAppOwnedCircle()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        await CreateAppAndClient(owner, appId, PermissionKeys.ReadCircleMembership);
        var def = await CreateRandomCircle(owner, appId);

        var response = await owner.RefitFor<IRefitOwnerCircleDefinition>().DisableCircleDefinition(def.Id.Value);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await owner.Admin.GetCircleDefinition(def.Id.Value)).Disabled, Is.True);
    }

    /// <summary>
    /// Permissions do not widen it: even holding every key an app may, the circle must name the
    /// calling app.  One row for the owner's own circle, one for another app's.
    /// </summary>
    [TestCase(false, TestName = "AppFailsToDisableOwnerCircle")]
    [TestCase(true, TestName = "AppFailsToDisableAnotherAppsCircle")]
    public async Task AppFailsToDisableCircleItDoesNotOwn(bool ownedByAnotherApp)
    {
        var owner = await LoginAsOwner();
        var appClient = await CreateAppAndClient(owner,
            TestAppPermissions.AllButSigning.ToArray());

        Guid? otherAppId = null;
        if (ownedByAnotherApp)
        {
            otherAppId = Guid.NewGuid();
            await CreateAppAndClient(owner, otherAppId.Value, PermissionKeys.ReadCircleMembership);
        }

        var def = await CreateRandomCircle(owner, otherAppId);

        var response = await appClient.RefitFor<IAppCircleDefinitionClient>().DisableCircleDefinition(def.Id.Value);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await owner.Admin.GetCircleDefinition(def.Id.Value)).Disabled, Is.False);
    }

    [Test]
    public async Task AppCanDeleteItsOwnCircle()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();

        // No permission keys, as with disable: owning the circle is the app's whole authority over it.
        var appClient = await CreateAppAndClient(owner, appId);
        var def = await CreateRandomCircle(owner, appId);

        var response = await appClient.RefitFor<IAppCircleDefinitionClient>().DeleteCircleDefinition(def.Id.Value);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var remaining = await owner.RefitFor<IRefitOwnerCircleDefinition>().GetCircleDefinitions();
        Assert.That(remaining.Content!.Any(c => c.Id == def.Id), Is.False);
    }

    [Test]
    public async Task AppFailsToDeleteAnotherAppsCircle()
    {
        var owner = await LoginAsOwner();
        var appClient = await CreateAppAndClient(owner,
            TestAppPermissions.AllButSigning.ToArray());

        var otherAppId = Guid.NewGuid();
        await CreateAppAndClient(owner, otherAppId, PermissionKeys.ReadCircleMembership);
        var def = await CreateRandomCircle(owner, otherAppId);

        var response = await appClient.RefitFor<IAppCircleDefinitionClient>().DeleteCircleDefinition(def.Id.Value);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await owner.Admin.GetCircleDefinition(def.Id.Value), Is.Not.Null);
    }

    [Test]
    public async Task OwnerFailsToDeleteCircleWithMembers()
    {
        var owner = await LoginAsOwner();
        var def = await CreateRandomCircle(owner);
        await GrantAsync(owner, def.Id.Value, Identities.Sam);

        var response = await owner.RefitFor<IRefitOwnerCircleDefinition>().DeleteCircleDefinition(def.Id.Value);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(TestUtils.ParseProblemDetails(response.Error!),
            Is.EqualTo(OdinClientErrorCode.CannotDeleteCircleWithMembers));
        Assert.That(await HoldsCircleAsync(owner, Identities.Sam, def.Id.Value), Is.True);
    }

    [Test]
    public async Task OwnerDeletesCircleAndRemovesItsMembers()
    {
        var owner = await LoginAsOwner();
        var def = await CreateRandomCircle(owner);
        await GrantAsync(owner, def.Id.Value, Identities.Sam);

        const string youAuthDomain = "removemembers.example.org";
        await owner.Admin.RegisterYouAuthDomain(new AsciiDomainName(youAuthDomain), [def.Id]);
        Assert.That(await MemberCountAsync(owner, def.Id.Value), Is.EqualTo(2), "an identity and a YouAuth domain");

        var response = await owner.RefitFor<IRefitOwnerCircleDefinition>()
            .DeleteCircleDefinition(def.Id.Value, removeMembers: true);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var remaining = await owner.RefitFor<IRefitOwnerCircleDefinition>().GetCircleDefinitions();
        Assert.That(remaining.Content!.Any(c => c.Id == def.Id), Is.False);
        Assert.That(await HoldsCircleAsync(owner, Identities.Sam, def.Id.Value), Is.False,
            "the identity's connection must no longer carry the circle");
        Assert.That(await MemberCountAsync(owner, def.Id.Value), Is.EqualTo(0),
            "no membership row may outlive the circle");
    }

    [Test]
    public async Task RemoveMembersOnABuiltInCircleRemovesNobody()
    {
        var owner = await LoginAsOwner();
        var friends = ContactsApp.FriendsCircle.Id.Value;
        await GrantAsync(owner, friends, Identities.Sam);

        var response = await owner.RefitFor<IRefitOwnerCircleDefinition>()
            .DeleteCircleDefinition(friends, removeMembers: true);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(TestUtils.ParseProblemDetails(response.Error!),
            Is.EqualTo(OdinClientErrorCode.CannotDeleteBuiltInCircle));

        // Refused before anyone was touched: a delete that cannot happen must not strip the circle.
        Assert.That(await HoldsCircleAsync(owner, Identities.Sam, friends), Is.True);
    }

    [Test]
    public async Task AppDeletesItsOwnCircleAndRemovesItsMembers()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();

        // No ManageCircleMembership: being allowed to delete the circle is what authorizes the revokes.
        var appClient = await CreateAppAndClient(owner, appId);
        var def = await CreateRandomCircle(owner, appId);
        await GrantAsync(owner, def.Id.Value, Identities.Sam);

        var response = await appClient.RefitFor<IAppCircleDefinitionClient>()
            .DeleteCircleDefinition(def.Id.Value, removeMembers: true);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await HoldsCircleAsync(owner, Identities.Sam, def.Id.Value), Is.False);
    }

    [Test]
    public async Task AppFailsToRemoveMembersOfAnotherAppsCircle()
    {
        var owner = await LoginAsOwner();
        var appClient = await CreateAppAndClient(owner, TestAppPermissions.AllButSigning.ToArray());

        var otherAppId = Guid.NewGuid();
        await CreateAppAndClient(owner, otherAppId);
        var def = await CreateRandomCircle(owner, otherAppId);
        await GrantAsync(owner, def.Id.Value, Identities.Sam);

        var response = await appClient.RefitFor<IAppCircleDefinitionClient>()
            .DeleteCircleDefinition(def.Id.Value, removeMembers: true);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await HoldsCircleAsync(owner, Identities.Sam, def.Id.Value), Is.True);
    }

    [Test]
    public async Task AppCanDisableAndEnableItsOwnCircleViaV2()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        var appClient = await CreateAppAndClient(owner, appId);
        var def = await CreateRandomCircle(owner, appId);
        var v2 = appClient.RefitFor<IConnectionNetworkHttpClientApiV2>();

        var disableResponse = await v2.DisableCircle(def.Id.Value);
        Assert.That(disableResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await owner.Admin.GetCircleDefinition(def.Id.Value)).Disabled, Is.True);

        var enableResponse = await v2.EnableCircle(def.Id.Value);
        Assert.That(enableResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await owner.Admin.GetCircleDefinition(def.Id.Value)).Disabled, Is.False);
    }

    [Test]
    public async Task OwnerDeletesCircleAndRemovesItsMembersViaV2()
    {
        var owner = await LoginAsOwner();
        var def = await CreateRandomCircle(owner);
        await GrantAsync(owner, def.Id.Value, Identities.Sam);
        var v2 = new V2ConnectionNetworkClient(owner.Identity, owner.Factory);

        var refused = await v2.DeleteCircleAsync(def.Id.Value);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(TestUtils.ParseProblemDetails(refused.Error!),
            Is.EqualTo(OdinClientErrorCode.CannotDeleteCircleWithMembers));

        var response = await v2.DeleteCircleAsync(def.Id.Value, removeMembers: true);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await HoldsCircleAsync(owner, Identities.Sam, def.Id.Value), Is.False);
        Assert.That(await MemberCountAsync(owner, def.Id.Value), Is.EqualTo(0));
    }

    [Test]
    public async Task AppDeletesItsOwnCircleAndRemovesItsMembersViaV2()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        var appClient = await CreateAppAndClient(owner, appId);
        var def = await CreateRandomCircle(owner, appId);
        await GrantAsync(owner, def.Id.Value, Identities.Sam);

        var response = await appClient.RefitFor<IConnectionNetworkHttpClientApiV2>()
            .DeleteCircle(def.Id.Value, removeMembers: true);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await HoldsCircleAsync(owner, Identities.Sam, def.Id.Value), Is.False);
    }

    [Test]
    public async Task AppFailsToDeleteOwnerCircleViaV2()
    {
        var owner = await LoginAsOwner();
        var appClient = await CreateAppAndClient(owner,
            TestAppPermissions.AllButSigning.ToArray());
        var def = await CreateRandomCircle(owner);

        var response = await appClient.RefitFor<IConnectionNetworkHttpClientApiV2>().DeleteCircle(def.Id.Value);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await owner.Admin.GetCircleDefinition(def.Id.Value), Is.Not.Null);
    }

    [Test]
    public async Task AppCreatesACircleOnItsOwnDriveViaV2()
    {
        var owner = await LoginAsOwner();
        var (app, drive) = await AppOwningADriveAsync(owner, DrivePermission.All, PermissionKeys.ReadConnections);

        var response = await app.RefitFor<IConnectionNetworkHttpClientApiV2>().CreateCircle(new CreateAppCircleRequest
        {
            Name = "made by the app",
            DriveGrants = [AppCircles.WriteOn(drive)],
            Permissions = new PermissionSet(PermissionKeys.ReadConnections)
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var circle = await owner.Admin.GetCircleDefinition(response.Content);
        Assert.That(circle.AppId, Is.EqualTo(app.AppId), "the circle belongs to the app that made it");
        Assert.That(circle.GrantOn, Is.EqualTo(CircleGrantOn.None), "an app's circle is granted by hand when it asks for nothing else");
        Assert.That(circle.DriveGrants.Single().PermissionedDrive.Drive, Is.EqualTo(drive));

        // and, owning it, the app can delete it
        var delete = await app.RefitFor<IConnectionNetworkHttpClientApiV2>().DeleteCircle(response.Content);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    /// <summary>
    /// Owning a drive is not reaching it: the app's registration decides that.  A circle the app could never add
    /// anyone to -- each add hands on the circle's access out of the app's own -- is refused when it is created.
    /// </summary>
    [Test]
    public async Task AppFailsToCreateACircleOnItsOwnDriveItCannotReachViaV2()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        // Made before the app registers: made after, the owner would make it as the app, on the app's grant
        var unreachable = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(unreachable, "owned, not granted", allowAnonymousReads: false, appId: appId);
        var app = await CreateAppAndClient(owner, appId);

        var response = await app.RefitFor<IConnectionNetworkHttpClientApiV2>().CreateCircle(new CreateAppCircleRequest
        {
            Name = "nobody can be added",
            DriveGrants = [AppCircles.WriteOn(unreachable)]
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task AppFailsToGrantMoreOnItsOwnDriveThanItHoldsViaV2()
    {
        var owner = await LoginAsOwner();
        var (app, drive) = await AppOwningADriveAsync(owner, DrivePermission.Read);

        var response = await app.RefitFor<IConnectionNetworkHttpClientApiV2>().CreateCircle(new CreateAppCircleRequest
        {
            Name = "write it cannot do itself",
            DriveGrants = [AppCircles.WriteOn(drive)]
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    // An app's circle every connection joins is held to the deposit-only rule and needs ReadConnections, since the app
    // may list its members; the other ways of enrolling stay with the built-in apps
    [TestCase(DrivePermission.Read | DrivePermission.Write, CircleGrantOn.Connect, true, HttpStatusCode.BadRequest,
        TestName = "AnAppsCircleEveryConnectionJoinsCantGrantRead")]
    [TestCase(DrivePermission.Write, CircleGrantOn.Connect, false, HttpStatusCode.Forbidden,
        TestName = "AnAppsCircleEveryConnectionJoinsNeedsReadConnections")]
    [TestCase(DrivePermission.Write, CircleGrantOn.Review, true, HttpStatusCode.BadRequest, TestName = "AnAppsCircleDoesntEnrolAtTheOwnersReview")]
    [TestCase(DrivePermission.Write, CircleGrantOn.OwnFlowConnect, true, HttpStatusCode.BadRequest,
        TestName = "AnAppsCircleDoesntEnrolThroughItsOwnFlow")]
    public async Task AnAppsCircleIsRefused(DrivePermission permission, CircleGrantOn grantOn, bool readsConnections, HttpStatusCode refusal)
    {
        var owner = await LoginAsOwner();
        var (app, drive) = await AppOwningADriveAsync(owner, DrivePermission.All, readsConnections ? [PermissionKeys.ReadConnections] : []);

        var response = await app.RefitFor<IConnectionNetworkHttpClientApiV2>().CreateCircle(new CreateAppCircleRequest
        {
            Name = "refused", GrantOn = grantOn,
            DriveGrants = [AppCircles.On(drive, permission)]
        });
        Assert.That(response.StatusCode, Is.EqualTo(refusal), response.Error?.Content);
    }

    /// <summary>
    /// An app that both owns a drive and holds <paramref name="access"/> on it.  Separate facts, set separately: the
    /// drive is created, the app registered with access to it, then the drive handed to the app.
    /// </summary>
    private static async Task<(AppSession App, TargetDrive Drive)> AppOwningADriveAsync(OwnerSession owner,
        DrivePermission access, params int[] permissionKeys)
    {
        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "the app's own", allowAnonymousReads: false);
        var app = await AppSession.SetupAsync(owner, drive, access, permissionKeys, knownAppId: appId);

        var handOver = await owner.RefitFor<IRefitDriveManagement>()
            .SetDriveOwningApp(new SetDriveOwningAppRequest
            {
                TargetDrive = drive, AppId = appId, DriveSlug = TestSlug.New(), DriveTypeSlug = TestSlug.DriveType
            });
        Assert.That(handOver.IsSuccessStatusCode, Is.True, $"arrange: handing the drive to the app failed: {handOver.StatusCode}");
        return (app, drive);
    }

    [Test]
    public async Task AppFailsToCreateACircleOnADriveItDoesNotOwnViaV2()
    {
        var owner = await LoginAsOwner();
        var app = await CreateAppAndClient(owner, Guid.NewGuid());
        var ownersDrive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(ownersDrive, "the owner's", allowAnonymousReads: false);

        var response = await app.RefitFor<IConnectionNetworkHttpClientApiV2>().CreateCircle(new CreateAppCircleRequest
        {
            Name = "reaching too far",
            DriveGrants = [AppCircles.WriteOn(ownersDrive)]
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task AppFailsToCreateACircleWithAKeyItDoesNotHoldViaV2()
    {
        var owner = await LoginAsOwner();
        var app = await CreateAppAndClient(owner, Guid.NewGuid(), PermissionKeys.ReadConnections);

        var response = await app.RefitFor<IConnectionNetworkHttpClientApiV2>().CreateCircle(new CreateAppCircleRequest
        {
            Name = "handing out more",
            Permissions = new PermissionSet(PermissionKeys.ReadWhoIFollow)
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    /// <summary>
    /// Owning the circle is enough to change who is in it: an app holding no permission key adds, removes and
    /// bulk-adds.  Membership is checked in either form an app's add can take -- a grant, or a deposit the owner
    /// converts later -- since which one depends on what the circle grants, not on who may add.
    /// </summary>
    [Test]
    public async Task AppManagesMembersOfItsOwnCircleWithoutAKeyViaV2()
    {
        var owner = await LoginAsOwner();
        var (app, circleId, drive) = await AppCircles.AppWithItsOwnCircleAsync(owner);
        var v2 = app.RefitFor<IConnectionNetworkHttpClientApiV2>();

        var add = await v2.GrantCircle(new AddCircleMembershipRequest { CircleId = circleId, OdinId = Identities.Sam });
        Assert.That(add.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await SamIsInCircleAsync(owner, circleId), Is.True, "Sam is not in the circle after the add");

        var revoke = await v2.RevokeCircle(new RevokeCircleMembershipRequest { CircleId = circleId, OdinId = Identities.Sam });
        Assert.That(revoke.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await SamIsInCircleAsync(owner, circleId), Is.False, "Sam is still in the circle after the revoke");

        var reviewCircleId = Guid.NewGuid();
        await owner.Admin.CreateCircle(reviewCircleId, "the app's reviewed circle",
            new PermissionSetGrantRequest { Drives = [AppCircles.WriteOn(drive)] }, app.AppId, CircleGrantOn.Review);
        var many = await v2.GrantCircleToMany(new AddManyCircleMembershipRequest { CircleId = reviewCircleId, OdinIds = [Identities.Sam] });
        Assert.That(many.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(many.Content!.Enrolled + many.Content.Deposited, Is.EqualTo(1), "the bulk add added nobody");
        Assert.That(await SamIsInCircleAsync(owner, reviewCircleId), Is.True, "Sam is not in the circle after the bulk add");
    }

    [Test]
    public async Task AppWithoutTheKeyCannotAddToAnotherAppsCircleViaV2()
    {
        var owner = await LoginAsOwner();
        var (_, othersCircleId, _) = await AppCircles.AppWithItsOwnCircleAsync(owner);
        var app = await CreateAppAndClient(owner, Guid.NewGuid());

        var add = await app.RefitFor<IConnectionNetworkHttpClientApiV2>()
            .GrantCircle(new AddCircleMembershipRequest { CircleId = othersCircleId, OdinId = Identities.Sam });
        Assert.That(add.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await SamIsInCircleAsync(owner, othersCircleId), Is.False);
    }

    /// <summary>
    /// An app holding <c>ManageCircleMembership</c> (as Chat does by default) may add to a circle it does not own
    /// (<c>GetCircleCallerMayChangeMembersOfAsync</c>).
    /// </summary>
    [Test]
    public async Task AppHoldingTheRetiredKeyCanStillAddToAnotherAppsCircleViaV2()
    {
        var owner = await LoginAsOwner();
        var (_, othersCircleId, drive) = await AppCircles.AppWithItsOwnCircleAsync(owner);
        var app = await AppSession.SetupAsync(owner, drive, DrivePermission.All, [PermissionKeys.ManageCircleMembership],
            knownAppId: Guid.NewGuid());

        var add = await app.RefitFor<IConnectionNetworkHttpClientApiV2>()
            .GrantCircle(new AddCircleMembershipRequest { CircleId = othersCircleId, OdinId = Identities.Sam });
        Assert.That(add.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await SamIsInCircleAsync(owner, othersCircleId), Is.True);
    }

    /// <summary>
    /// The Filesync case (#2243): an app's circle granted Read on its drive, a member the owner added holds it with
    /// the storage key, and the app widens it to Read+React+Comment.  No deposit is needed, so the member has the new
    /// permission at once and keeps the key.
    /// </summary>
    [Test]
    public async Task AppWidensItsOwnCircleAndItsMemberKeepsTheKey()
    {
        var owner = await LoginAsOwner();
        var (app, drive) = await AppOwningADriveAsync(owner, DrivePermission.All);
        var circleId = await AppCreatesCircleAsync(app, drive, DrivePermission.Read);
        await GrantAsync(owner, circleId, Identities.Sam);
        Assert.That((await SamsGrantOnAsync(owner, circleId, drive))!.IsKeyedRead, Is.True, "arrange: the owner's grant carries the key");

        var widened = DrivePermission.Read | DrivePermission.React | DrivePermission.Comment;
        var update = await app.RefitFor<IAppCircleDefinitionClient>()
            .UpdateCircleDefinition(await WithGrantAsync(owner, circleId, drive, widened));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);

        var grant = await SamsGrantOnAsync(owner, circleId, drive);
        Assert.That(grant.PermissionedDrive.Permission, Is.EqualTo(widened));
        Assert.That(grant.IsKeyedRead, Is.True, "the member keeps the storage key it held");
        Assert.That((await SamsStoreAsync(owner)).DepositedGrants.Any(d => d.CircleId == circleId), Is.False,
            "nothing new to key, so nothing to deposit");
        Assert.That((await owner.Admin.GetCircleDefinition(circleId)).DriveGrants.Single().PermissionedDrive.Permission,
            Is.EqualTo(widened));
    }

    /// <summary>
    /// A Read the member didn't hold needs a key only their Peer Key can wrap: the app's update deposits it as a
    /// re-grant, the member stays in the circle meanwhile, and the next touch with the Peer Key in scope (here the
    /// owner granting another circle) converts it over the grant.
    /// </summary>
    [Test]
    public async Task AppAddsReadToItsOwnCircleThroughARegrantDepositViaV2()
    {
        var owner = await LoginAsOwner();
        var (app, drive) = await AppOwningADriveAsync(owner, DrivePermission.All);
        var circleId = await AppCreatesCircleAsync(app, drive, DrivePermission.Write);
        await GrantAsync(owner, circleId, Identities.Sam);

        var update = await app.RefitFor<IConnectionNetworkHttpClientApiV2>()
            .UpdateCircleDefinition(await WithGrantAsync(owner, circleId, drive, DrivePermission.Read | DrivePermission.Write));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);

        var store = await SamsStoreAsync(owner);
        Assert.That(store.CircleGrants.ContainsKey(circleId), Is.True, "the member stays in the circle");
        var meanwhile = store.CircleGrants[circleId].KeyStoreKeyEncryptedDriveGrants.Single(g => g.PermissionedDrive.Drive == drive);
        Assert.That(meanwhile.PermissionedDrive.Permission.HasFlag(DrivePermission.Write), Is.True,
            "the Write the member held carries on until the deposit converts");
        Assert.That(store.DepositedGrants.Single(d => d.CircleId == circleId).Regrant, Is.True);
        Assert.That(await MemberCountAsync(owner, circleId), Is.EqualTo(1));

        var otherCircle = await CreateRandomCircle(owner);
        await GrantAsync(owner, otherCircle.Id.Value, Identities.Sam);

        var grant = await SamsGrantOnAsync(owner, circleId, drive);
        Assert.That(grant.PermissionedDrive.Permission, Is.EqualTo(DrivePermission.Read | DrivePermission.Write));
        Assert.That(grant.IsKeyedRead, Is.True, "the re-grant converted over the grant, with the key");
        Assert.That((await SamsStoreAsync(owner)).DepositedGrants.Any(d => d.CircleId == circleId), Is.False);
    }

    /// <summary>
    /// Sam's add is still a deposit waiting to convert when the app widens the circle: the deposit is made again for the
    /// definition as it is now, so it converts to that rather than to the one it was made for.
    /// </summary>
    [Test]
    public async Task AppUpdateRedepositsAMemberStillPending()
    {
        var owner = await LoginAsOwner();
        var (app, drive) = await AppOwningADriveAsync(owner, DrivePermission.All);
        var circleId = await AppCreatesCircleAsync(app, drive, DrivePermission.Read);
        await AppCircles.AddMemberAsync(app, circleId, Identities.Sam);
        Assert.That((await SamsStoreAsync(owner)).DepositedGrants.Any(d => d.CircleId == circleId), Is.True,
            "arrange: a Read circle's add is a deposit");

        var widened = DrivePermission.Read | DrivePermission.Write;
        var update = await app.RefitFor<IAppCircleDefinitionClient>().UpdateCircleDefinition(await WithGrantAsync(owner, circleId, drive, widened));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);

        var deposit = (await SamsStoreAsync(owner)).DepositedGrants.Single(d => d.CircleId == circleId);
        Assert.That(deposit.Regrant, Is.False, "Sam isn't a member yet");
        var driveGrant = deposit.DriveGrants.Single();
        Assert.That(driveGrant.PermissionedDrive.Permission, Is.EqualTo(widened));
        Assert.That(driveGrant.SealedStorageKey, Is.Not.Null);
    }

    // The update is bounded as creation is: no permission key the app doesn't hold, no access it doesn't hold, and
    // only its own circle.  Each refusal leaves the definition and the member's grant as they were.

    [Test]
    public async Task AppFailsToUpdateItsOwnCircleWithAKeyItDoesNotHold()
    {
        var owner = await LoginAsOwner();
        var (app, drive) = await AppOwningADriveAsync(owner, DrivePermission.All);
        var def = await CircleWithSamAsync(owner, app, drive);
        def.Permissions = new PermissionSet(PermissionKeys.ReadWhoIFollow);

        await AssertUpdateRefusedAsync(owner, app, def, drive);
    }

    /// <summary>The app holds Write on the owner's drive, so only the rule about drives it doesn't own can refuse.</summary>
    [Test]
    public async Task AppFailsToUpdateItsOwnCircleOntoADriveItDoesNotOwn()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "the app's own", allowAnonymousReads: false);
        var ownersDrive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(ownersDrive, "the owner's", allowAnonymousReads: false);
        var app = await AppSession.SetupAsync(owner, new PermissionSetGrantRequest
        {
            Drives = [AppCircles.On(drive, DrivePermission.All), AppCircles.WriteOn(ownersDrive)]
        }, knownAppId: appId);
        var handOver = await owner.RefitFor<IRefitDriveManagement>().SetDriveOwningApp(new SetDriveOwningAppRequest
        {
            TargetDrive = drive, AppId = appId, DriveSlug = TestSlug.New(), DriveTypeSlug = TestSlug.DriveType
        });
        Assert.That(handOver.IsSuccessStatusCode, Is.True, "arrange: handing the drive to the app failed");

        var def = await CircleWithSamAsync(owner, app, drive);
        def.DriveGrants = def.DriveGrants.Append(AppCircles.WriteOn(ownersDrive)).ToList();

        await AssertUpdateRefusedAsync(owner, app, def, drive);
    }

    [Test]
    public async Task AppFailsToUpdateAnotherAppsCircle()
    {
        var owner = await LoginAsOwner();
        var (app, _) = await AppOwningADriveAsync(owner, DrivePermission.All);
        var (other, othersDrive) = await AppOwningADriveAsync(owner, DrivePermission.All);
        var def = await CircleWithSamAsync(owner, other, othersDrive);
        def.DriveGrants.Single().PermissionedDrive.Permission = DrivePermission.Read | DrivePermission.Comment;

        await AssertUpdateRefusedAsync(owner, app, def, othersDrive);
    }

    /// <summary>
    /// An update the definition's own checks refuse (here: granting nothing at all) is refused before any member is
    /// re-granted for it, so Sam keeps the grant he had.
    /// </summary>
    [Test]
    public async Task AppUpdateRefusedByTheDefinitionsChecksLeavesMembersAlone()
    {
        var owner = await LoginAsOwner();
        var (app, drive) = await AppOwningADriveAsync(owner, DrivePermission.All);
        var def = await CircleWithSamAsync(owner, app, drive);
        def.DriveGrants = [];

        var update = await app.RefitFor<IAppCircleDefinitionClient>().UpdateCircleDefinition(def);
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), update.Error?.Content);

        var grant = await SamsGrantOnAsync(owner, def.Id.Value, drive);
        Assert.That(grant, Is.Not.Null, "Sam's grant must not have been re-granted for the refused definition");
        Assert.That(grant.IsKeyedRead, Is.True);
    }

    /// <summary>
    /// A circle the owner adopted into the app keeps the kind the owner gave it: the app may rename it, but not move it
    /// to a designation or an enrolment of its own (Review is how Recovery keeps the unvetted out).
    /// </summary>
    [Test]
    public async Task AppKeepsTheKindOfAnAdoptedReviewCircle()
    {
        var owner = await LoginAsOwner();
        var (app, drive) = await AppOwningADriveAsync(owner, DrivePermission.All, PermissionKeys.ReadConnections);
        var circleId = Guid.NewGuid();
        await owner.Admin.CreateCircle(circleId, $"{circleId:N} adopted", new PermissionSetGrantRequest { Drives = [AppCircles.WriteOn(drive)] },
            app.AppId, CircleGrantOn.Review, CircleDesignation.Audience);
        var client = app.RefitFor<IAppCircleDefinitionClient>();

        var renamed = await owner.Admin.GetCircleDefinition(circleId);
        renamed.Name = "renamed by the app";
        var rename = await client.UpdateCircleDefinition(renamed);
        Assert.That(rename.StatusCode, Is.EqualTo(HttpStatusCode.OK), rename.Error?.Content);

        var toPersonal = await owner.Admin.GetCircleDefinition(circleId);
        toPersonal.Designation = CircleDesignation.Personal;
        Assert.That((await client.UpdateCircleDefinition(toPersonal)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var toConnect = await owner.Admin.GetCircleDefinition(circleId);
        toConnect.GrantOn = CircleGrantOn.Connect;
        Assert.That((await client.UpdateCircleDefinition(toConnect)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var after = await owner.Admin.GetCircleDefinition(circleId);
        Assert.That(after.Name, Is.EqualTo("renamed by the app"));
        Assert.That(after.Designation, Is.EqualTo(CircleDesignation.Audience));
        Assert.That(after.GrantOn, Is.EqualTo(CircleGrantOn.Review));
    }

    /// <summary>A circle <paramref name="app"/> made granting Read on <paramref name="drive"/>, with Sam in it.</summary>
    private static async Task<CircleDefinition> CircleWithSamAsync(OwnerSession owner, AppSession app, TargetDrive drive)
    {
        var circleId = await AppCreatesCircleAsync(app, drive, DrivePermission.Read);
        await GrantAsync(owner, circleId, Identities.Sam);
        return await owner.Admin.GetCircleDefinition(circleId);
    }

    /// <summary><paramref name="app"/>'s update is refused, and the circle and Sam's Read grant are as they were.</summary>
    private async Task AssertUpdateRefusedAsync(OwnerSession owner, AppSession app, CircleDefinition def, TargetDrive drive)
    {
        var circleId = def.Id.Value;
        var update = await app.RefitFor<IAppCircleDefinitionClient>().UpdateCircleDefinition(def);
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), update.Error?.Content);

        var after = await owner.Admin.GetCircleDefinition(circleId);
        Assert.That(after.DriveGrants.Single().PermissionedDrive.Permission, Is.EqualTo(DrivePermission.Read));
        Assert.That(after.Permissions?.Keys ?? [], Is.Empty);
        Assert.That((await SamsGrantOnAsync(owner, circleId, drive)).PermissionedDrive.Permission, Is.EqualTo(DrivePermission.Read));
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

    private async Task<PeerKeyStore> SamsStoreAsync(OwnerSession owner)
    {
        var icr = await Host.GetTenantScope(owner.Identity.DomainName)
            .Resolve<CircleNetworkStorage>().GetAsync(new OdinId(Identities.Sam));
        return icr!.PeerKeyStore;
    }

    private async Task<DriveGrant> SamsGrantOnAsync(OwnerSession owner, Guid circleId, TargetDrive drive)
    {
        var store = await SamsStoreAsync(owner);
        return store.CircleGrants.TryGetValue(circleId, out var cg)
            ? cg.KeyStoreKeyEncryptedDriveGrants.SingleOrDefault(g => g.PermissionedDrive.Drive == drive)
            : null;
    }

    private async Task<bool> SamIsInCircleAsync(OwnerSession owner, Guid circleId)
    {
        var store = await SamsStoreAsync(owner);
        return store.CircleGrants.ContainsKey(circleId) || store.DepositedGrants.Any(d => d.CircleId == circleId);
    }

    [Test]
    public async Task AppFailsToDisableOwnerCircleViaV2()
    {
        var owner = await LoginAsOwner();
        var appClient = await CreateAppAndClient(owner,
            TestAppPermissions.AllButSigning.ToArray());
        var def = await CreateRandomCircle(owner);

        var response = await appClient.RefitFor<IConnectionNetworkHttpClientApiV2>().DisableCircle(def.Id.Value);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await owner.Admin.GetCircleDefinition(def.Id.Value)).Disabled, Is.False);
    }

    [Test]
    public async Task AppFailsToCreateCircleDefinition()
    {
        var owner = await LoginAsOwner();
        var appClient = await CreateAppAndClient(owner, PermissionKeys.ReadCircleMembership);
        var response = await appClient.RefitFor<IAppCircleDefinitionClient>().CreateCircleDefinition(
            new CreateCircleRequest()
            {
                Id = Guid.NewGuid(),
                Name = "test",
                DriveGrants = default,
                Description = "test"
            });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    // -------------------------------------------------------------------------------------------
    // Arrange
    // -------------------------------------------------------------------------------------------

    /// <summary>
    /// The drive the four-identity mesh is built over. Fixed rather than minted per test so the mesh
    /// can be baked into the baseline snapshot once (see <see cref="WarmTenantBaselineAsync"/>); it
    /// also has to be a drive no other arrange here creates, because
    /// <see cref="MeshCircleIdAsync"/> identifies the mesh circle by it.
    /// </summary>
    private static readonly TargetDrive HobbitMeshDrive = new()
    {
        Alias = Guid.Parse("a1b2c3d4-0000-4000-8000-000000000001"),
        Type = Guid.Parse("a1b2c3d4-0000-4000-8000-000000000002")
    };

    /// <summary>
    /// Bakes the four-identity mesh the original got from <c>Scenarios.CreateConnectedHobbits</c> into
    /// the baseline, minus the per-hobbit app registration nothing here reads. Connections, circles and
    /// drives are snapshot state, so the eighteen handshakes run once for the fixture rather than once
    /// per mesh test. The nine tests that do not read the mesh are unaffected: each looks its circles
    /// and definitions up by an id it minted itself, never by counting what the tenant holds.
    /// </summary>
    protected override async Task WarmTenantBaselineAsync()
    {
        await base.WarmTenantBaselineAsync();

        var hobbits = new List<OwnerSession>();
        foreach (var identity in HostIdentities)
        {
            hobbits.Add(await LoginAsOwner(identity));
        }

        await PeerFlow.ConnectAllAsync(hobbits, HobbitMeshDrive);
    }

    /// <summary>
    /// The circle <see cref="PeerFlow.ConnectAllAsync"/> created for this identity and granted to
    /// every peer, found by the one thing that distinguishes it: it is the circle that grants
    /// <see cref="HobbitMeshDrive"/>. See the class remarks for why it has to be read back at all.
    /// </summary>
    private static async Task<Guid> MeshCircleIdAsync(OwnerSession owner)
    {
        var response = await owner.RefitFor<IRefitOwnerCircleDefinition>().GetCircleDefinitions();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var matches = response.Content!
            .Where(d => d.DriveGrants != null &&
                        d.DriveGrants.Any(g => g.PermissionedDrive.Drive == HobbitMeshDrive))
            .ToList();

        Assert.That(matches.Count, Is.EqualTo(1),
            "exactly one circle should grant the drive the mesh connect was built over");
        return matches.Single().Id.Value;
    }

    /// <summary>
    /// A circle over a drive minted for it, optionally handed to <paramref name="owningAppId"/> once
    /// created. The create endpoint takes an AppId, but the owner-side helper this uses does not carry
    /// one, so the circle is adopted immediately afterwards instead.
    /// </summary>
    /// <remarks>
    /// The circle carries no permission keys. The original's helper took them, but no call site here
    /// ever supplied one, so the parameter has been dropped rather than carried as always-empty.
    /// </remarks>
    private static async Task<CircleDefinition> CreateRandomCircle(OwnerSession owner, Guid? owningAppId = null)
    {
        var titleId = Guid.NewGuid();

        var appDrive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(appDrive, $"Drive for {titleId}", allowAnonymousReads: false);

        // The id leads the name: a slug is made from the name's first 14 characters (#1939), and
        // "Random circle ..." would give every circle here the same one, so the second adopted into one
        // app would be refused.
        var circleId = Guid.NewGuid();
        await owner.Admin.CreateCircle(circleId, $"{titleId:N} random circle", new PermissionSetGrantRequest()
        {
            Drives = new DriveGrantRequest[]
            {
                new()
                {
                    PermissionedDrive = new()
                    {
                        Drive = appDrive,
                        Permission = DrivePermission.All
                    }
                }
            },
            PermissionSet = new PermissionSet()
        });

        var def = await owner.Admin.GetCircleDefinition(circleId);

        if (owningAppId.HasValue)
        {
            var response = await owner.RefitFor<IRefitOwnerCircleDefinition>().SetCircleOwningApp(
                new SetCircleOwningAppRequest
                {
                    CircleId = circleId,
                    AppId = owningAppId.Value
                });
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            def.AppId = owningAppId.Value;
        }

        return def;
    }

    private static Task<AppSession> CreateAppAndClient(OwnerSession owner, params int[] permissionKeys)
    {
        return CreateAppAndClient(owner, Guid.NewGuid(), permissionKeys);
    }

    /// <summary>
    /// Same, with the app's id chosen by the caller -- needed when the test also has to create
    /// circles owned by that app.
    /// </summary>
    /// <remarks>
    /// Byte-for-byte the same body as <c>Ported/Transit/AppTransitClients.CreateAppAsync</c>, down to
    /// the drive label, bar this one's caller-chosen app id. Not merged here because that file is
    /// owned elsewhere; promoting one shared helper is tracked as follow-up work.
    /// </remarks>
    private static async Task<AppSession> CreateAppAndClient(OwnerSession owner, Guid appId,
        params int[] permissionKeys)
    {
        var appDrive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(appDrive, "Some Drive 1", allowAnonymousReads: false);

        return await AppSession.SetupAsync(owner, appDrive, DrivePermission.All, permissionKeys, knownAppId: appId);
    }

    private static async Task GrantAsync(OwnerSession owner, Guid circleId, string identity)
    {
        var grant = await owner.Connections.GrantCircle(circleId, new OdinId(identity));
        Assert.That(grant.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"granting {identity} failed");
    }

    private static async Task<bool> HoldsCircleAsync(OwnerSession owner, string identity, Guid circleId)
    {
        var info = await owner.Connections.GetConnectionInfo(new OdinId(identity));
        Assert.That(info.IsSuccessStatusCode, Is.True);
        return info.Content!.AccessGrant.CircleGrants.Any(cg => cg.CircleId == circleId);
    }

    private static async Task<int> MemberCountAsync(OwnerSession owner, Guid circleId)
    {
        var response = await owner.RefitFor<ICircleMembershipOwnerHttpClient>()
            .GetDomainsInCircle(new GetCircleMembersRequest { CircleId = circleId });
        Assert.That(response.IsSuccessStatusCode, Is.True);
        return response.Content!.Count;
    }

    private static Task<Refit.ApiResponse<List<CircleDomainResult>>> GetDomainsInCircle(AppSession app, Guid circleId)
    {
        return app.RefitFor<ICircleMembershipAppHttpClient>().GetDomainsInCircle(new GetCircleMembersRequest()
        {
            CircleId = circleId
        });
    }

    /// <summary>
    /// The platform's circle ids (its apps', installed or not, and its retired circles') are not the owner's to take:
    /// provisioning makes them, and older registrations may still name the retired ones.
    /// </summary>
    [Test]
    public async Task TheOwnerCantCreateACircleUnderAnIdThePlatformReserves()
    {
        var owner = await LoginAsOwner();
        foreach (var id in new[]
                 {
                     CommunityApp.CommunityCircle.Id.Value,
                     Odin.Services.Configuration.VersionUpgrade.Version20tov21.V20ToV21VersionMigrationService.RetiredCircleIds[^1]
                 })
        {
            var response = await owner.Admin.TryCreateCircle(id, $"{Guid.NewGuid():N}"[..12], new PermissionSetGrantRequest());
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), $"{id}: {response.Error?.Content}");
        }

        // Made for the app that owns it, before it is installed: only at the slug the platform gives it, which the app's
        // install finds it by
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "a drive", allowAnonymousReads: false);
        var elsewhere = await owner.Admin.TryCreateCircle(CommunityApp.CommunityCircle.Id.Value, "community elsewhere",
            new PermissionSetGrantRequest { Drives = [AppCircles.WriteOn(drive)] }, CommunityApp.AppId);
        Assert.That(elsewhere.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), elsewhere.Error?.Content);
        Assert.That(elsewhere.Error?.Content, Does.Contain("is at slug"));
    }
}
