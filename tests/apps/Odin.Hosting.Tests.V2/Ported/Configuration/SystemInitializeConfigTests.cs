using Odin.Test.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Hosting.Controllers.OwnerToken.AppManagement;
using Odin.Hosting.Controllers.OwnerToken.Drive;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Apps;
using Odin.Hosting.Tests.OwnerApi.ApiClient.PublicPrivateKey;
using Odin.Hosting.Tests._Universal.ApiClient.Owner.CircleMembership;
using Odin.Hosting.Tests._Universal.ApiClient.Owner.Configuration;
using Odin.Hosting.Tests._Universal.ApiClient.Owner.DriveManagement;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.Tests.V2.OwnerConsole;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Configuration;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using Odin.Services.Registry;
using Odin.Services.Util;

namespace Odin.Hosting.Tests.V2.Ported.Configuration;

/// <summary>
/// Port of <c>OwnerApi/Configuration/SystemInit/SystemInitializeConfigTests</c>. Initial setup is
/// itself the system under test: <c>isconfigured</c> flips false → true, the built-in drives and
/// system circles appear with the grants the product promises, and extra drives / circles named in
/// the request are created alongside them.
/// </summary>
/// <remarks>
/// <para>
/// <b>The un-initialized tenant.</b> The original got one from
/// <c>RunBeforeAnyTests(initializeIdentity: false)</c>. Here <see cref="V2Fixture.InitializeIdentities"/>
/// is false, so the baseline still logs in — which sets the owner password, required before
/// <c>OdinHost.TakeBaselineAsync</c> snapshots the identity DB — and stops there, deliberately
/// skipping <c>Admin.InitializeIdentity()</c>. Same approach as
/// <c>Ported/DriveManagement/HandleDriveAddedRegressionTests</c>. Verified: the snapshot is taken
/// pre-init, so every test starts with <c>isconfigured</c> false and the first assertion of
/// <see cref="CanInitializeSystem_WithAllKeys"/> would fail loudly if that ever stopped holding.
/// </para>
/// <para>
/// The three originals each pinned a different identity (Pippin / Samwise / Frodo) only because a
/// <c>WebScaffold</c> run shares identities process-wide and initial setup is one-way. Per-test reset
/// removes that constraint, so all three run as the fixture default; a second identity would cost a
/// tenant materialisation plus a reset per test for nothing.
/// </para>
/// <para>
/// The whole fixture's SUT is the admin surface, so every call goes through
/// <see cref="OwnerSession.RefitFor{T}"/> rather than <c>owner.Admin</c> — splitting it would swap in
/// <c>OwnerAdmin</c>'s opinionated defaults (page size, metadata) under assertions that read them.
/// The public-key endpoints are anonymous guest routes, so they are reached with
/// <see cref="AnonymousHttp.AnonymousRefitFor{T}"/> rather than the owner factory, which would wrap
/// them in shared-secret encryption.
/// </para>
/// <para>No caller matrix in the original and none added.</para>
/// </remarks>
[TestFixture]
public class SystemInitializeConfigTests : V2Fixture
{
    /// <summary>The system under test is initial setup itself, so the tenants must not be initialized.</summary>
    protected override bool InitializeIdentities => false;

    [Test]
    public async Task CanInitializeSystem_WithAllKeys()
    {
        var owner = await LoginAsOwner();
        var config = owner.RefitFor<IRefitOwnerConfiguration>();

        //success = system drives created, other drives created
        var getIsIdentityConfiguredResponse1 = await config.IsIdentityConfigured();
        Assert.That(getIsIdentityConfiguredResponse1.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(getIsIdentityConfiguredResponse1.Content, Is.False);

        var setupConfig = new InitialSetupRequest
        {
            Drives = null,
            Circles = null
        };

        var initIdentityResponse = await config.InitializeIdentity(setupConfig);
        Assert.That(initIdentityResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var getIsIdentityConfiguredResponse = await config.IsIdentityConfigured();
        Assert.That(getIsIdentityConfiguredResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(getIsIdentityConfiguredResponse.Content, Is.True);

        var keys = PublicKeyClient();

        //
        // No signing key yet: setup makes none, the owner's browser makes it at its first login
        // (docs/owner-keys.md, "The signing key")
        //
        var signingKey = await keys.GetSigningPublicKey();
        Assert.That(signingKey.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        //
        // Online Ecc key should exist
        var onlineEccPk = await keys.GetEccOnlinePublicKey();
        Assert.That(onlineEccPk.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(onlineEccPk.Content!.PublicKeyJwkBase64Url.Length, Is.GreaterThan(0));
        Assert.That(onlineEccPk.Content.CRC32c, Is.GreaterThan(0));

        //
        // Online Ecc key should exist
        var offlineEccPk = await keys.GetEccOfflinePublicKey();
        Assert.That(offlineEccPk.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(offlineEccPk.Content!.Length, Is.GreaterThan(0));
    }

    [Test]
    public async Task CanInitializeSystem_WithNoAdditionalDrives_and_NoAdditionalCircles()
    {
        var owner = await LoginAsOwner();
        var config = owner.RefitFor<IRefitOwnerConfiguration>();

        //success = system drives created, other drives created

        var getIsIdentityConfiguredResponse1 = await config.IsIdentityConfigured();
        Assert.That(getIsIdentityConfiguredResponse1.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(getIsIdentityConfiguredResponse1.Content, Is.False);

        var setupConfig = new InitialSetupRequest
        {
            Drives = null,
            Circles = null
        };

        var initIdentityResponse = await config.InitializeIdentity(setupConfig);
        Assert.That(initIdentityResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var getIsIdentityConfiguredResponse = await config.IsIdentityConfigured();
        Assert.That(getIsIdentityConfiguredResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(getIsIdentityConfiguredResponse.Content, Is.True);

        //
        // system drives should be created
        //
        var createdDrivesResponse = await owner.RefitFor<IRefitDriveManagement>()
            .GetDrives(new GetDrivesRequest { PageNumber = 1, PageSize = 100 });
        Assert.That(createdDrivesResponse.Content, Is.Not.Null);

        var createdDrives = createdDrivesResponse.Content!;
        Assert.That(createdDrives.Results.Count, Is.EqualTo(ProtectedDrivesMadeAtSetup.Count));

        // WalletDrive is deliberately absent: it is no longer seeded for new identities, and only
        // the ones that already had it keep it.  So is the Chat drive, which is Private: the owner's browser
        // makes it, below.
        Assert.That(createdDrives.Results.Select(cd => cd.TargetDriveInfo), Is.SupersetOf(new[]
        {
            ContactsApp.ContactDrive,
            ContactsApp.ProfileDrive,
            MomentsApp.MomentsDrive,
            ChatApp.ListsDrive,
            ChatApp.StickerDrive,
            FeedApp.FeedDrive,
            HomePageApp.HomePageConfigDrive,
            FeedApp.PublicPostsChannelDrive
        }));
        Assert.That(createdDrives.Results.Select(cd => cd.TargetDriveInfo), Has.None.EqualTo(ChatApp.ChatDrive),
            "setup makes no Chat drive");

        var getCircleDefinitionsResponse = await owner.RefitFor<IRefitOwnerCircleDefinition>()
            .GetCircleDefinitions();
        Assert.That(getCircleDefinitionsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(getCircleDefinitionsResponse.Content, Is.Not.Null);
        var circleDefs = getCircleDefinitionsResponse.Content!.ToList();

        // Only the built-in apps' circles: the Confirmed and Auto system circles retired (#1809).
        var seededCircles = CirclesMadeAtSetup.Select(c => (Guid)c.Id).Distinct().Count();
        Assert.That(circleDefs.Count, Is.EqualTo(seededCircles));
        Assert.That(circleDefs.Any(c => (Guid)c.Id == (Guid)GuidId.FromString("we_are_connected")), Is.False,
            "the Confirmed Connections circle is no longer provisioned");

        //
        // The Chat app waits for its drive, and its circle with it (CirclesMadeAtSetup, above): the owner's browser
        // makes the drive, and the server then registers Chat
        //
        Assert.That(await owner.Admin.IsAppRegistered(ChatApp.AppId), Is.False, "Chat isn't registered before its drive is made");
        Assert.That(circleDefs.Select(c => (Guid)c.Id), Has.None.EqualTo(ChatApp.ChatCircle.Id.Value), "nor is its circle made");
        var (zkMasterKey, _, _) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(owner, OwnerLogin.DefaultPassword);
        await ZkOwnerSteps.CreateMissingDrivesAsync(owner, zkMasterKey);

        //
        // The Chat app should be registered with ReadWrite access to its app-level drives
        //
        var chatAppRegResponse = await owner.RefitFor<IRefitOwnerAppRegistration>()
            .GetRegisteredApp(new GetAppRequest { AppId = ChatApp.AppId });
        Assert.That(chatAppRegResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var chatAppReg = chatAppRegResponse.Content;
        Assert.That(chatAppReg, Is.Not.Null, "chat app was not found");

        void AssertChatAppReadWrite(TargetDrive drive)
        {
            Assert.That(chatAppReg!.Grant.DriveGrants.SingleOrDefault(dg =>
                    dg.PermissionedDrive.Drive == drive &&
                    dg.PermissionedDrive.Permission.HasFlag(DrivePermission.ReadWrite)), Is.Not.Null,
                $"chat app should have ReadWrite on drive [{drive}]");
        }

        AssertChatAppReadWrite(ChatApp.ChatDrive);
        AssertChatAppReadWrite(ChatApp.ListsDrive);
        AssertChatAppReadWrite(ChatApp.StickerDrive);

        Assert.That(chatAppReg!.Grant.PermissionSet.Keys, Is.SupersetOf(new[]
        {
            PermissionKeys.ManageContacts, PermissionKeys.ManageProfile, PermissionKeys.ManageCircleMembership
        }));
        Assert.That(chatAppReg.CircleMemberPermissionSetGrantRequest.Drives.Select(d => (d.PermissionedDrive.Drive, d.PermissionedDrive.Permission)),
            Is.EquivalentTo(new[] { (ChatApp.ChatDrive, DrivePermission.Write | DrivePermission.React) }),
            "Chat's circle members get the Chat drive alone");

        var contactsAppRegResponse = await owner.RefitFor<IRefitOwnerAppRegistration>()
            .GetRegisteredApp(new GetAppRequest { AppId = ContactsApp.AppId });
        Assert.That(contactsAppRegResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(contactsAppRegResponse.Content!.Grant.PermissionSet.Keys, Is.EquivalentTo(new[]
        {
            PermissionKeys.ManageContacts, PermissionKeys.ManageProfile, PermissionKeys.ReadConnections,
            PermissionKeys.UseTransitRead, PermissionKeys.ReadConnectionRequests, PermissionKeys.SendIntroductions,
            PermissionKeys.ReadCircleMembership
        }), "Contacts keeps the identity's people and circles");
    }

    [Test]
    public async Task CanCreateSystemDrives_With_AdditionalDrivesAndCircles()
    {
        var owner = await LoginAsOwner();

        var standardProfileDrive = ContactsApp.ProfileDrive;

        var newDrive = new CreateDriveRequest
        {
            DriveSlug = TestSlug.New(),
            DriveTypeSlug = TestSlug.DriveType,
            Name = "test",
            AllowAnonymousReads = true,
            Metadata = "",
            TargetDrive = TargetDrive.NewTargetDrive()
        };

        var additionalCircleRequest = new CreateCircleRequest
        {
            Id = Guid.NewGuid(),
            Name = "le circle",
            Description = "an additional circle",
            DriveGrants = new[]
            {
                new DriveGrantRequest
                {
                    PermissionedDrive = new PermissionedDrive
                    {
                        Drive = standardProfileDrive,
                        Permission = DrivePermission.Read
                    }
                }
            }
        };

        var setupConfig = new InitialSetupRequest
        {
            Drives = new List<CreateDriveRequest> { newDrive },
            Circles = new List<CreateCircleRequest> { additionalCircleRequest }
        };

        var initIdentityResponse = await owner.RefitFor<IRefitOwnerConfiguration>().InitializeIdentity(setupConfig);
        Assert.That(initIdentityResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        //check if system drives exist
        var expectedDrives = ProtectedDrivesMadeAtSetup.Concat([newDrive.TargetDrive]).ToList();

        var createdDrivesResponse = await owner.RefitFor<IRefitDriveManagement>()
            .GetDrives(new GetDrivesRequest { PageNumber = 1, PageSize = 100 });
        Assert.That(createdDrivesResponse.Content, Is.Not.Null);
        var createdDrives = createdDrivesResponse.Content!;
        Assert.That(createdDrives.Results.Count, Is.EqualTo(expectedDrives.Count));

        Assert.That(createdDrives.Results.Select(cd => cd.TargetDriveInfo), Is.SupersetOf(expectedDrives));

        var getCircleDefinitionsResponse = await owner.RefitFor<IRefitOwnerCircleDefinition>()
            .GetCircleDefinitions();
        Assert.That(getCircleDefinitionsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(getCircleDefinitionsResponse.Content, Is.Not.Null);
        var circleDefs = getCircleDefinitionsResponse.Content!.ToList();

        //
        // additional circle exists
        //
        var additionalCircle = circleDefs.SingleOrDefault(c => c.Id == additionalCircleRequest.Id);
        Assert.That(additionalCircle, Is.Not.Null);
        Assert.That(additionalCircle!.Name, Is.EqualTo("le circle"));
        Assert.That(additionalCircle.Description, Is.EqualTo("an additional circle"));
        Assert.That(
            additionalCircle.DriveGrants.Count(dg => dg.PermissionedDrive == additionalCircle.DriveGrants.Single().PermissionedDrive),
            Is.EqualTo(1),
            "The contact drive should be in the additional circle");
    }

    /// <summary>
    /// The setup call's drives list never creates a core app's drive.  The Chat drive is the owner's browser's to make,
    /// on the route that registers Chat with it: named in the list it is refused, whatever sharing model it is given.
    /// Over the V2 route.
    /// </summary>
    [Test]
    public async Task TheSetupCallRefusesADrivesListNamingTheMissingChatDriveWhateverSharingModelItGives()
    {
        var owner = await LoginAsOwner();
        var setup = owner.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>();
        var zkMasterKey = (await ZkOwnerSteps.CreateKeysAsync(owner, OwnerLogin.DefaultPassword)).MasterKey;
        var chat = PlatformApps.DriveDefinition(ChatApp.ChatDrive);

        // The setup wizard's call carries the identity's first-run token, which a setup uses up.  The registry isn't reset
        // between tests, so the registration is put back as it was
        var registration = await Host.Server.Services.GetRequiredService<IIdentityRegistry>().GetAsync(PrimaryIdentity);
        var original = registration.FirstRunToken;
        var firstRunToken = Guid.NewGuid();
        registration.FirstRunToken = firstRunToken;
        try
        {
            var privateShare = AppInstalls.OwnDrive(chat, zkMasterKey);
            privateShare.SharingModel = DriveSharingModel.SelectiveShare;
            foreach (var (drive, how) in new[]
                     {
                         (OlderIdentityDrives.ServerShare(chat), "with no sharing model"), (privateShare, "Private Share"),
                         (AppInstalls.OwnDrive(chat, zkMasterKey), "Private, with keys from the browser")
                     })
            {
                var refused = await setup.Initialize(new InitialSetupRequest { FirstRunToken = firstRunToken, Drives = [drive] });

                Assert.That((refused.StatusCode, refused.ErrorCode()), Is.EqualTo((HttpStatusCode.BadRequest, OdinClientErrorCode.InvalidDrive)),
                    $"{how}: {refused.Error?.Content}");
                Assert.That(refused.Error!.Content, Does.Contain("core app"), $"{how}: refused as a core app's drive");

                // Refused before anything was done: no drive made, the Chat drive or any other, and the token not used up
                Assert.That((await owner.Admin.GetDrives()).Select(d => d.TargetDriveInfo), Is.Empty, $"{how}: no drive was made");
                Assert.That(registration.FirstRunToken, Is.EqualTo((Guid?)firstRunToken), $"{how}: the first-run token is still there");
            }

            // Without it the same call, with the same token, sets the identity up, and the Chat drive is still the browser's to make
            var done = await setup.Initialize(new InitialSetupRequest { FirstRunToken = firstRunToken, Drives = [] });
            Assert.That((done.StatusCode, done.Content), Is.EqualTo((HttpStatusCode.OK, true)), done.Error?.Content);
            Assert.That(registration.FirstRunToken, Is.Null, "the setup used the token up");
            Assert.That((await ZkOwnerSteps.Client(owner).GetMissingDrives()).Content!.Select(d => (d.TargetDrive, d.SharingModel)),
                Does.Contain((ChatApp.ChatDrive, DriveSharingModel.Private)));
        }
        finally
        {
            registration.FirstRunToken = original;
        }
    }

    /// <summary>
    /// The public-key routes live under the anonymous guest surface, so they are called with a
    /// credential-free client bound to the identity's host header — not the owner factory, whose
    /// shared-secret handler would encrypt a request the endpoint expects in the clear.
    /// </summary>
    private IPublicPrivateKeyHttpClientForOwner PublicKeyClient()
        => Host.AnonymousRefitFor<IPublicPrivateKeyHttpClientForOwner>(PrimaryIdentity);
}
