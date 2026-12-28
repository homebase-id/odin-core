using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Crypto;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Hosting.Controllers.OwnerToken.AppManagement;
using Odin.Hosting.Controllers.OwnerToken.YouAuth;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Apps;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Services.Apps;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Membership.Circles;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Apps.Platform;
using Odin.Test.Helpers;

namespace Odin.Hosting.Tests.V2.Ported.Apps;

/// <summary>
/// Port of <c>OwnerApi/Apps/AppRegistrationTests</c>. What the owner console can say about an app:
/// register it (with or without a CORS host, a drive grant, authorized circles), hand a client a
/// token, revoke it, and change its permissions after the fact.
/// </summary>
/// <remarks>
/// The transit permissions are the interesting half: asking for <c>UseTransitRead</c> or
/// <c>UseTransitWrite</c> is what silently earns an app its ICR key and read/write on the transient
/// temp drive, and giving the permission back has to take both away again -- so each of those four
/// combinations is pinned on registration and again on update.
/// <para>
/// The app-management endpoints are still V1 only, so the calls under test go through the V1 Refit
/// surface (<see cref="IRefitOwnerAppRegistration"/>) over the in-process pipeline, reached via
/// <see cref="AppsApi"/>. The register/read pair is used raw rather than through
/// <c>owner.Admin.RegisterApp</c> because several of these tests are about a registration that must
/// be refused, and the <c>Admin</c> helpers throw on non-2xx by design.
/// </para>
/// </remarks>
[TestFixture]
public class AppRegistrationTests : V2Fixture
{
    /// <summary>
    /// The identities stand for ones made before the Chat drive was created Private (#2418): each keeps the Server Share
    /// Chat drive setup made, with the Chat circle and the Chat app's registration.
    /// </summary>
    protected override bool IdentitiesHaveAnOlderIdentitysChatDrive => true;

    /// <summary>
    /// An install makes the drives the app owns, as its request defines them, and grants them in the same call: the app
    /// before anything of its own exists only in the request.
    /// </summary>
    [Test]
    public async Task AnAppIsInstalledWithItsOwnDriveInOneCall()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();

        var install = await owner.Admin.TryRegisterApp(appId, GrantOn(drive), ownDrives: [OwnDrive(drive, "the app's own")]);
        Assert.That(install.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK), install.Error?.Content);

        var made = await DriveAsync(owner, drive);
        Assert.That((made?.Name, made?.AppId, made?.OwnerOnly), Is.EqualTo(("the app's own", (Guid?)appId, (bool?)true)),
            "not the drive the install asked for");
        var registration = (await owner.RefitFor<IRefitOwnerAppRegistration>().GetRegisteredApp(new GetAppRequest { AppId = appId })).Content!;
        Assert.That(registration.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive), Does.Contain(drive));
    }

    /// <summary>
    /// An install refused after it made its drive leaves nothing behind that refuses the next try: the drive's row goes
    /// with the transaction, and its empty folder on disk doesn't block making the drive again.
    /// </summary>
    [Test]
    public async Task ARefusedInstallCanBeTriedAgain()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();

        // Refused after its drive is made: a circle every connection joins, by an app that may not read connections
        var everyone = new CreateAppCircleRequest
        {
            Name = "everyone", Slug = TestSlug.New(), GrantOn = CircleGrantOn.Connect,
            DriveGrants = [AppCircles.WriteOn(drive)], Permissions = new PermissionSet()
        };
        var refused = await owner.Admin.TryRegisterApp(appId, GrantOn(drive), ownDrives: [OwnDrive(drive, "the app's own")],
            circles: [everyone]);
        Assert.That(refused.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Forbidden), "the circle was declared");
        Assert.That(await DriveAsync(owner, drive), Is.Null, "the refused install left its drive");

        var install = await owner.Admin.TryRegisterApp(appId, GrantOn(drive), ownDrives: [OwnDrive(drive, "the app's own")]);
        Assert.That(install.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK), install.Error?.Content);
    }

    /// <summary>
    /// A circle declared with an id is made under it, which is what lets identities that address it by id find it again
    /// after a reinstall; one declared without gets an id the server makes.
    /// </summary>
    [Test]
    public async Task ACircleDeclaredWithAnIdKeepsIt()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();
        var named = WriteCircle(drive, Guid.NewGuid());
        var unnamed = WriteCircle(drive);

        var install = await owner.Admin.TryRegisterApp(appId, GrantOn(drive), ownDrives: [OwnDrive(drive, "the app's own")],
            circles: [named, unnamed]);
        Assert.That(install.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK), install.Error?.Content);

        var (scope, _) = await MigrationContextAsync(owner);
        var circles = Autofac.ResolutionExtensions.Resolve<CircleDefinitionService>(scope);
        Assert.That((await circles.GetCircleByAppSlugAsync(appId, named.Slug))?.Id.Value, Is.EqualTo(named.Id),
            "not under the id the install declared");
        Assert.That((await circles.GetCircleByAppSlugAsync(appId, unnamed.Slug))?.Id.Value, Is.Not.Null.And.Not.EqualTo(Guid.Empty));
    }

    /// <summary>An install can't declare an id another circle has, nor one the platform gives another app's circle.</summary>
    [Test]
    public async Task AnInstallCantDeclareACircleIdThatIsTaken()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();

        var takesChats = await owner.Admin.TryRegisterApp(Guid.NewGuid(), GrantOn(drive),
            ownDrives: [OwnDrive(drive, "the app's own")], circles: [WriteCircle(drive, ChatApp.ChatCircle.Id.Value)]);
        Assert.That(takesChats.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Forbidden), "declared Chat's circle id");

        var takesRetired = await owner.Admin.TryRegisterApp(Guid.NewGuid(), GrantOn(drive),
            ownDrives: [OwnDrive(drive, "the app's own")],
            circles: [WriteCircle(drive, Odin.Services.Configuration.VersionUpgrade.Version19tov20.V19ToV20VersionMigrationService.RetiredSystemCircleIds[0])]);
        Assert.That(takesRetired.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Forbidden), "declared a retired system circle's id");
        var takesFamily = await owner.Admin.TryRegisterApp(Guid.NewGuid(), GrantOn(drive),
            ownDrives: [OwnDrive(drive, "the app's own")],
            circles: [WriteCircle(drive, Odin.Services.Configuration.VersionUpgrade.Version20tov21.V20ToV21VersionMigrationService.RetiredCircleIds[^1])]);
        Assert.That(takesFamily.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Forbidden), "declared the retired Family circle's id");

        var first = WriteCircle(drive, Guid.NewGuid());
        var firstApp = await owner.Admin.TryRegisterApp(Guid.NewGuid(), GrantOn(drive), ownDrives: [OwnDrive(drive, "the app's own")],
            circles: [first]);
        Assert.That(firstApp.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK), firstApp.Error?.Content);

        var otherDrive = TargetDrive.NewTargetDrive();
        var secondCircle = WriteCircle(otherDrive, first.Id);
        var second = await owner.Admin.TryRegisterApp(Guid.NewGuid(), GrantOn(otherDrive),
            ownDrives: [OwnDrive(otherDrive, "another's own")], circles: [secondCircle]);
        Assert.That(second.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.BadRequest), "declared an id another circle has");

        var twice = Guid.NewGuid();
        var thirdDrive = TargetDrive.NewTargetDrive();
        var sameIdTwice = await owner.Admin.TryRegisterApp(Guid.NewGuid(), GrantOn(thirdDrive),
            ownDrives: [OwnDrive(thirdDrive, "the app's own")], circles: [WriteCircle(thirdDrive, twice), WriteCircle(thirdDrive, twice)]);
        Assert.That(sameIdTwice.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.BadRequest), "declared one id twice");
        Assert.That(sameIdTwice.Error?.Content, Does.Contain("declared twice"));
    }

    /// <summary>An app installed again, after an uninstall took its circle, makes it again under the id it declares.</summary>
    [Test]
    public async Task AReinstallKeepsADeclaredCircleId()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();
        var circle = WriteCircle(drive, Guid.NewGuid());
        Task<Refit.ApiResponse<RedactedAppRegistration>> Install() => owner.Admin.TryRegisterApp(appId, GrantOn(drive),
            ownDrives: [OwnDrive(drive, "the app's own")], circles: [circle]);

        Assert.That((await Install()).StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK), "arrange: first install");
        Assert.That(await owner.Admin.Uninstall(appId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(System.Net.HttpStatusCode.OK));
        await RunPurgeAsync(owner);

        var again = await Install();
        Assert.That(again.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK), again.Error?.Content);
        var (scope, _) = await MigrationContextAsync(owner);
        Assert.That((await Autofac.ResolutionExtensions.Resolve<CircleDefinitionService>(scope).GetCircleByAppSlugAsync(appId, circle.Slug))?.Id.Value,
            Is.EqualTo(circle.Id), "the reinstall didn't keep the declared id");
    }

    /// <summary>
    /// A circle made for an app before it was installed (Community's, by the owner) under another id is the one at that
    /// slug: an install declaring another id there is refused rather than quietly keeping the circle under the old id.
    /// </summary>
    [Test]
    public async Task ADeclaredIdIsRefusedWhenTheAppsCircleAtThatSlugHasAnother()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "a drive", allowAnonymousReads: false);
        var (scope, _) = await MigrationContextAsync(owner);
        await Autofac.ResolutionExtensions.Resolve<CircleDefinitionService>(scope).CreateAsync(new CreateCircleRequest
        {
            Id = Guid.NewGuid(), Name = "Community", Slug = CommunityApp.CommunityCircle.Slug, AppId = CommunityApp.AppId,
            DriveGrants = [AppCircles.WriteOn(drive)], Permissions = new PermissionSet()
        });

        var refused = await owner.Admin.TryRegisterApp(CommunityApp.AppId, new PermissionSetGrantRequest(),
            ownDrives: AppInstalls.OwnDrivesOf(CommunityApp.AppId), circles: AppInstalls.CirclesOf(CommunityApp.AppId));
        Assert.That(refused.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.BadRequest), refused.Error?.Content);
        Assert.That(refused.Error?.Content, Does.Contain("under another id"));
    }

    /// <summary>A platform app's well-known circle id goes with the slug the platform gives it, which upgrades find it by.</summary>
    [Test]
    public async Task AWellKnownCircleIdIsDeclaredAtItsSlugOnly()
    {
        var owner = await LoginAsOwner();
        Assert.That(await owner.Admin.Uninstall(MomentsApp.AppId, deleteOwnedCirclesAndDrives: true),
            Is.EqualTo(System.Net.HttpStatusCode.OK));
        await RunPurgeAsync(owner);

        var circle = AppInstalls.CirclesOf(MomentsApp.AppId).Single();
        circle.Slug = new OdinSlug("not-moments");
        var registration = MomentsApp.Definition.Registration!;
        var refused = await owner.Admin.TryRegisterApp(MomentsApp.AppId,
            new PermissionSetGrantRequest { PermissionSet = registration.PermissionSet, Drives = registration.Drives },
            ownDrives: AppInstalls.OwnDrivesOf(MomentsApp.AppId), circles: [circle]);
        Assert.That(refused.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.BadRequest), refused.Error?.Content);
        Assert.That(refused.Error?.Content, Does.Contain("is at slug").And.Contain("moments"));
    }

    /// <summary>A drive the install names that is already there is left as it is, and granted.</summary>
    [Test]
    public async Task AnInstallLeavesADriveThatIsThereAsItIs()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "made before", allowAnonymousReads: false, appId: appId,
            driveSlug: TestSlug.New(), driveTypeSlug: TestSlug.DriveType);

        var install = await owner.Admin.TryRegisterApp(appId, GrantOn(drive), ownDrives: [OwnDrive(drive, "asked for")]);
        Assert.That(install.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK), install.Error?.Content);
        Assert.That((await DriveAsync(owner, drive))?.Name, Is.EqualTo("made before"));
    }

    /// <summary>
    /// An install makes only its own drives: not one named for another app, nor another app's in the platform tree
    /// (Vault's), nor does it count another app's existing drive as its own.  Refused whole: no drive and no registration
    /// are left behind.
    /// </summary>
    [Test]
    public async Task AnInstallCantMakeAnotherAppsDrive()
    {
        var owner = await LoginAsOwner();

        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();
        var forAnother = OwnDrive(drive, "for another");
        forAnother.AppId = Guid.NewGuid();
        var refused = await owner.Admin.TryRegisterApp(appId, GrantOn(drive), ownDrives: [forAnother]);
        Assert.That(refused.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Forbidden), "made a drive for another app");
        Assert.That(await DriveAsync(owner, drive), Is.Null, "the refused install left its drive");
        Assert.That(await owner.Admin.IsAppRegistered(appId), Is.False, "the refused install left its registration");

        var vault = PlatformApps.DriveDefinition(VaultApp.VaultDrive);
        var vaultBefore = await DriveAsync(owner, vault.TargetDrive);
        var otherAppId = Guid.NewGuid();
        var takesVaults = await owner.Admin.TryRegisterApp(otherAppId, new PermissionSetGrantRequest(),
            ownDrives: [OwnDrive(vault.TargetDrive, vault.Name)]);
        Assert.That(takesVaults.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Forbidden), "made Vault's drive for another app");
        Assert.That((await DriveAsync(owner, vault.TargetDrive))?.AppId, Is.EqualTo(vaultBefore?.AppId),
            "the refused install made or took Vault's drive");
        Assert.That(await owner.Admin.IsAppRegistered(otherAppId), Is.False, "the refused install left its registration");

        var anothersDrive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(anothersDrive, "another's", allowAnonymousReads: false, appId: Guid.NewGuid(),
            driveSlug: TestSlug.New(), driveTypeSlug: TestSlug.DriveType);
        var takesAnothers = await owner.Admin.TryRegisterApp(Guid.NewGuid(), GrantOn(anothersDrive),
            ownDrives: [OwnDrive(anothersDrive, "mine now")]);
        Assert.That(takesAnothers.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Forbidden), "counted another app's drive as its own");
    }

    private static Odin.Services.Drives.Management.CreateDriveRequest OwnDrive(TargetDrive drive, string name) => new()
    {
        Name = name, TargetDrive = drive, Metadata = "", OwnerOnly = true,
        DriveSlug = TestSlug.New(), DriveTypeSlug = TestSlug.DriveType
    };

    // A circle an install declares, granting Write on the app's drive
    private static CreateAppCircleRequest WriteCircle(TargetDrive drive, Guid? id = null) => new()
    {
        Id = id, Name = "circle", Slug = TestSlug.New(), DriveGrants = [AppCircles.WriteOn(drive)], Permissions = new PermissionSet()
    };

    private static PermissionSetGrantRequest GrantOn(TargetDrive drive) => new() { Drives = [AppCircles.On(drive, DrivePermission.ReadWrite)] };

    private static async Task<Odin.Hosting.Controllers.OwnerToken.Drive.OwnerClientDriveData> DriveAsync(OwnerSession owner,
        TargetDrive drive) =>
        (await owner.Admin.GetDrives()).SingleOrDefault(d => d.TargetDriveInfo == drive);

    [Test]
    public async Task RegisterNewApp()
    {
        var owner = await LoginAsOwner();
        await AddSampleAppNoDrive(owner, Guid.NewGuid(), "API Tests Sample App-register", "photos.odin.earth");
    }

    /// <summary>
    /// Registering an app again would have given it a new key store key and left its clients holding the old one
    /// (#2039): it is refused, and a client registered before still reads the app's drive.
    /// </summary>
    [Test]
    public async Task RegisteringAnAppAgainIsRefusedAndItsClientsKeepTheirAccess()
    {
        var owner = await LoginAsOwner();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "Registered twice");
        var app = await AppSession.SetupAsync(owner, drive, DrivePermission.Read);
        var (upload, _, _, _) = await owner.Drives.Writer.CreateEncryptedFile(drive.Alias,
            ZkTestFiles.Metadata(Guid.NewGuid(), "still readable"), transitOptions: null!);
        Assert.That(upload.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK), upload.Error?.Content);

        var again = await owner.Admin.TryRegisterApp(app.AppId, new PermissionSetGrantRequest
        {
            Drives = [new DriveGrantRequest { PermissionedDrive = new PermissionedDrive { Drive = drive, Permission = DrivePermission.Read } }]
        });
        Assert.That(again.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.BadRequest), again.Error?.Content);
        Assert.That(again.Error!.Content, Does.Contain(nameof(OdinClientErrorCode.AppAlreadyRegistered)).IgnoreCase);

        var read = await app.Drives.Reader.GetFileHeaderAsync(drive.Alias, upload.Content!.FileId);
        Assert.That(read.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK), read.Error?.Content);
        Assert.That(read.Content!.SharedSecretEncryptedKeyHeader.EncryptedAesKey, Is.Not.Empty,
            "the client's key store key still opens the drive's key");
    }

    [Test]
    public async Task RegisterNewAppWith_UseTransitWrite_HasReadWriteOnTransientTempDrive_and_ICR_Key()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();

        var response = await svc.RegisterApp(new AppRegistrationRequest
        {
            AppId = applicationId,
            AppSlug = OwnerAdmin.SlugFor(applicationId),
            Name = "App with Use Transit Read Access",
            PermissionSet = new PermissionSet(new List<int> { PermissionKeys.UseTransitWrite }),
            Drives = null,
            CorsHostName = default
        });
        Assert.That(response.IsSuccessStatusCode, Is.True);

        var appResponse = await svc.GetRegisteredApp(new GetAppRequest { AppId = applicationId });
        Assert.That(appResponse.IsSuccessStatusCode, Is.True, $"Could not retrieve the app {applicationId}");

        var registeredApp = appResponse.Content;
        Assert.That(registeredApp, Is.Not.Null, "App should exist");

        Assert.That(registeredApp.Grant.PermissionSet.HasKey(PermissionKeys.UseTransitWrite), Is.True);
        Assert.That(registeredApp.Grant.HasIcrKey, Is.True, "missing icr key but UseTransit is true");

        var transientDriveGrant = registeredApp.Grant.DriveGrants.SingleOrDefault(dg =>
            dg.PermissionedDrive.Drive == SystemDriveConstants.TransientTempDrive);
        Assert.That(transientDriveGrant, Is.Not.Null);
        Assert.That(transientDriveGrant!.PermissionedDrive.Permission.HasFlag(DrivePermission.ReadWrite), Is.True);
    }

    [Test]
    public async Task RegisterNewAppWith_UseTransitRead_HasReadWriteOnTransientTempDrive_and_ICR_Key()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();

        var response = await svc.RegisterApp(new AppRegistrationRequest
        {
            AppId = applicationId,
            AppSlug = OwnerAdmin.SlugFor(applicationId),
            Name = "App with Use Transit Read Access",
            PermissionSet = new PermissionSet(new List<int> { PermissionKeys.UseTransitRead }),
            Drives = null,
            CorsHostName = default
        });
        Assert.That(response.IsSuccessStatusCode, Is.True);

        var appResponse = await svc.GetRegisteredApp(new GetAppRequest { AppId = applicationId });
        Assert.That(appResponse.IsSuccessStatusCode, Is.True, $"Could not retrieve the app {applicationId}");

        var registeredApp = appResponse.Content;
        Assert.That(registeredApp, Is.Not.Null, "App should exist");

        Assert.That(registeredApp.Grant.PermissionSet.HasKey(PermissionKeys.UseTransitRead), Is.True);
        Assert.That(registeredApp.Grant.HasIcrKey, Is.True, "missing icr key but UseTransit is true");

        var transientDriveGrant = registeredApp.Grant.DriveGrants.SingleOrDefault(dg =>
            dg.PermissionedDrive.Drive == SystemDriveConstants.TransientTempDrive);
        Assert.That(transientDriveGrant, Is.Not.Null);
        Assert.That(transientDriveGrant!.PermissionedDrive.Permission.HasFlag(DrivePermission.ReadWrite), Is.True);
    }

    [Test]
    public async Task RegisterNewApp_Without_UseTransitWrite_HasNoIcrKey_AndDoesNotHavePermissionOn_TransientTempDrive()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();

        var response = await svc.RegisterApp(new AppRegistrationRequest
        {
            AppId = applicationId,
            AppSlug = OwnerAdmin.SlugFor(applicationId),
            Name = "App with Use Transit Access",
            PermissionSet = new PermissionSet(new List<int>()),
            Drives = null,
            CorsHostName = default
        });
        Assert.That(response.IsSuccessStatusCode, Is.True);

        var appResponse = await svc.GetRegisteredApp(new GetAppRequest { AppId = applicationId });
        Assert.That(appResponse.IsSuccessStatusCode, Is.True, $"Could not retrieve the app {applicationId}");

        var registeredApp = appResponse.Content;
        Assert.That(registeredApp, Is.Not.Null, "App should exist");

        Assert.That(registeredApp.Grant.PermissionSet.HasKey(PermissionKeys.UseTransitWrite), Is.False);
        Assert.That(registeredApp.Grant.HasIcrKey, Is.False,
            "Icr key should not be present when UseTransit permission is not given");

        var transientDriveGrant = registeredApp.Grant.DriveGrants.SingleOrDefault(dg =>
            dg.PermissionedDrive.Drive == SystemDriveConstants.TransientTempDrive);
        Assert.That(transientDriveGrant, Is.Null);
    }

    [Test]
    public async Task RegisterNewApp_Without_UseTransitRead_HasNoIcrKey_AndDoesNotHavePermissionOn_TransientTempDrive()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();

        var response = await svc.RegisterApp(new AppRegistrationRequest
        {
            AppId = applicationId,
            AppSlug = OwnerAdmin.SlugFor(applicationId),
            Name = "App with Use Transit Access",
            PermissionSet = new PermissionSet(new List<int>()),
            Drives = null,
            CorsHostName = default
        });
        Assert.That(response.IsSuccessStatusCode, Is.True);

        var appResponse = await svc.GetRegisteredApp(new GetAppRequest { AppId = applicationId });
        Assert.That(appResponse.IsSuccessStatusCode, Is.True, $"Could not retrieve the app {applicationId}");

        var registeredApp = appResponse.Content;
        Assert.That(registeredApp, Is.Not.Null, "App should exist");

        Assert.That(registeredApp.Grant.PermissionSet.HasKey(PermissionKeys.UseTransitRead), Is.False);
        Assert.That(registeredApp.Grant.HasIcrKey, Is.False,
            "Icr key should not be present when UseTransit permission is not given");

        var transientDriveGrant = registeredApp.Grant.DriveGrants.SingleOrDefault(dg =>
            dg.PermissionedDrive.Drive == SystemDriveConstants.TransientTempDrive);
        Assert.That(transientDriveGrant, Is.Null);
    }

    [Test]
    public async Task AppPermissionUpdate_Keeps_TransientDriveWhen_UseTransitWrite_IsGranted()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var appPermissionsGrant = new PermissionSetGrantRequest
        {
            Drives = null,
            PermissionSet = new PermissionSet([])
        };

        await owner.Admin.RegisterApp(applicationId, appPermissionsGrant);

        //
        // Should not have icr or transient temp drive
        //
        var appReg = await GetSampleApp(owner, applicationId);
        Assert.That(appReg.Grant.PermissionSet.HasKey(PermissionKeys.UseTransitWrite), Is.False);
        Assert.That(appReg.Grant.HasIcrKey, Is.False);
        Assert.That(
            appReg.Grant.DriveGrants.SingleOrDefault(dg =>
                dg.PermissionedDrive.Drive == SystemDriveConstants.TransientTempDrive),
            Is.Null);

        appPermissionsGrant.PermissionSet = new PermissionSet(new List<int> { PermissionKeys.UseTransitWrite });
        await UpdateAppPermissions(owner, applicationId, appPermissionsGrant);

        var updatedAppReg = await GetSampleApp(owner, applicationId);
        Assert.That(updatedAppReg.Grant.PermissionSet.HasKey(PermissionKeys.UseTransitWrite), Is.True);
        Assert.That(updatedAppReg.Grant.HasIcrKey, Is.True);

        var transientDriveGrant = updatedAppReg.Grant.DriveGrants.SingleOrDefault(dg =>
            dg.PermissionedDrive.Drive == SystemDriveConstants.TransientTempDrive);
        Assert.That(transientDriveGrant, Is.Not.Null);
    }

    [Test]
    public async Task AppPermissionUpdate_Keeps_TransientDriveWhen_UseTransitRead_IsGranted()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var appPermissionsGrant = new PermissionSetGrantRequest
        {
            Drives = null,
            PermissionSet = new PermissionSet(new List<int>())
        };

        await owner.Admin.RegisterApp(applicationId, appPermissionsGrant);

        //
        // Should not have icr or transient temp drive
        //
        var appReg = await GetSampleApp(owner, applicationId);
        Assert.That(appReg.Grant.PermissionSet.HasKey(PermissionKeys.UseTransitRead), Is.False);
        Assert.That(appReg.Grant.HasIcrKey, Is.False);
        Assert.That(
            appReg.Grant.DriveGrants.SingleOrDefault(dg =>
                dg.PermissionedDrive.Drive == SystemDriveConstants.TransientTempDrive),
            Is.Null);

        appPermissionsGrant.PermissionSet = new PermissionSet(new List<int> { PermissionKeys.UseTransitRead });
        await UpdateAppPermissions(owner, applicationId, appPermissionsGrant);

        var updatedAppReg = await GetSampleApp(owner, applicationId);
        Assert.That(updatedAppReg.Grant.PermissionSet.HasKey(PermissionKeys.UseTransitRead), Is.True);
        Assert.That(updatedAppReg.Grant.HasIcrKey, Is.True);

        var transientDriveGrant = updatedAppReg.Grant.DriveGrants.SingleOrDefault(dg =>
            dg.PermissionedDrive.Drive == SystemDriveConstants.TransientTempDrive);
        Assert.That(transientDriveGrant, Is.Not.Null);
    }

    [Test]
    public async Task RevokingUseTransitWrite_RemovesIcrKey_And_TransientTempDrive()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var appPermissionsGrant = new PermissionSetGrantRequest
        {
            Drives = null,
            PermissionSet = new PermissionSet(new List<int> { PermissionKeys.UseTransitWrite })
        };

        await owner.Admin.RegisterApp(applicationId, appPermissionsGrant);

        var appReg = await GetSampleApp(owner, applicationId);
        Assert.That(appReg.Grant.PermissionSet.HasKey(PermissionKeys.UseTransitWrite), Is.True);
        Assert.That(appReg.Grant.HasIcrKey, Is.True);

        appPermissionsGrant.PermissionSet = new PermissionSet(); //remove use transit
        await UpdateAppPermissions(owner, applicationId, appPermissionsGrant);

        var updatedAppReg = await GetSampleApp(owner, applicationId);
        Assert.That(updatedAppReg.Grant.PermissionSet.HasKey(PermissionKeys.UseTransitWrite), Is.False);
        Assert.That(updatedAppReg.Grant.HasIcrKey, Is.False);

        var transientDriveGrant = updatedAppReg.Grant.DriveGrants.SingleOrDefault(dg =>
            dg.PermissionedDrive.Drive == SystemDriveConstants.TransientTempDrive);
        Assert.That(transientDriveGrant, Is.Null);
    }

    [Test]
    public async Task RevokingUseTransitRead_RemovesIcrKey_And_TransientTempDrive()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var appPermissionsGrant = new PermissionSetGrantRequest
        {
            Drives = null,
            PermissionSet = new PermissionSet(new List<int> { PermissionKeys.UseTransitRead })
        };

        await owner.Admin.RegisterApp(applicationId, appPermissionsGrant);

        var appReg = await GetSampleApp(owner, applicationId);
        Assert.That(appReg.Grant.PermissionSet.HasKey(PermissionKeys.UseTransitRead), Is.True);
        Assert.That(appReg.Grant.HasIcrKey, Is.True);

        appPermissionsGrant.PermissionSet = new PermissionSet(); //remove use transit
        await UpdateAppPermissions(owner, applicationId, appPermissionsGrant);

        var updatedAppReg = await GetSampleApp(owner, applicationId);
        Assert.That(updatedAppReg.Grant.PermissionSet.HasKey(PermissionKeys.UseTransitRead), Is.False);
        Assert.That(updatedAppReg.Grant.HasIcrKey, Is.False);

        var transientDriveGrant = updatedAppReg.Grant.DriveGrants.SingleOrDefault(dg =>
            dg.PermissionedDrive.Drive == SystemDriveConstants.TransientTempDrive);
        Assert.That(transientDriveGrant, Is.Null);
    }

    // Raw JSON: an empty or blank slug can't be sent as an OdinSlug at all.
    [Test]
    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public async Task ABuiltinAppRegisteredWithoutASlugIsRefused(string appSlug)
    {
        // No exceptions (#1901): a built-in's slug comes from its tree definition, and the caller sends
        // it like any other app.  The server does not fill it in.
        var owner = await LoginAsOwner();
        var (client, ss) = owner.NewAdminHttpClient();

        var response = await RefitCreator.RestServiceFor<IRawSlugRequests>(client, ss).RegisterApp(new Dictionary<string, object>
        {
            ["appId"] = ChatApp.AppId,
            ["appSlug"] = appSlug,
            ["name"] = "Chat without a slug"
        });

        Assert.That(response.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.BadRequest), response.Error?.Content);
        Assert.That(response.Error?.Content, Does.Contain("\"errorCode\":\"argumentError\""));
    }

    [Test]
    public async Task FailToRegisterNewAppWithInvalidCorsHostName()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();

        var response = await svc.RegisterApp(new AppRegistrationRequest
        {
            AppId = applicationId,
            AppSlug = OwnerAdmin.SlugFor(applicationId),
            Name = "API Tests Sample App-register",
            PermissionSet = null,
            Drives = null,
            CorsHostName = "*.odin.earth"
        });

        Assert.That(response.IsSuccessStatusCode, Is.False,
            $"Should have failed to add app registration.  Status code was {response.StatusCode}");

        var appResponse = await svc.GetRegisteredApp(new GetAppRequest { AppId = applicationId });
        Assert.That(appResponse.IsSuccessStatusCode, Is.True, $"Could not retrieve the app {applicationId}");
        Assert.That(appResponse.Content, Is.Null, "There should be no app");
    }

    [Test]
    public async Task RegisterNewAppWithCorsHostNameAndPort()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var corsHostName = "somewhere.odin.earth:444";
        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();

        var response = await svc.RegisterApp(new AppRegistrationRequest
        {
            AppId = applicationId,
            AppSlug = OwnerAdmin.SlugFor(applicationId),
            Name = "API Tests Sample App-register",
            PermissionSet = null,
            Drives = null,
            CorsHostName = corsHostName
        });

        Assert.That(response.IsSuccessStatusCode, Is.True, $"Status code was {response.StatusCode}");

        var appResponse = await svc.GetRegisteredApp(new GetAppRequest { AppId = applicationId });
        Assert.That(appResponse.IsSuccessStatusCode, Is.True, $"Could not retrieve the app {applicationId}");
        Assert.That(appResponse.Content, Is.Not.Null);
        Assert.That(appResponse.Content!.CorsHostName, Is.EqualTo(corsHostName));
    }

    [Test]
    public async Task FailToRegisterNewAppWithCorsHostNameAndInvalidPort()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();

        var response = await svc.RegisterApp(new AppRegistrationRequest
        {
            AppId = applicationId,
            AppSlug = OwnerAdmin.SlugFor(applicationId),
            Name = "API Tests Sample App-register",
            PermissionSet = null,
            Drives = null,
            CorsHostName = "somewhere.odin.earth:3AC"
        });

        Assert.That(response.IsSuccessStatusCode, Is.False, $"Status code was {response.StatusCode}");

        var appResponse = await svc.GetRegisteredApp(new GetAppRequest { AppId = applicationId });
        Assert.That(appResponse.IsSuccessStatusCode, Is.True, $"Could not retrieve the app {applicationId}");
        Assert.That(appResponse.Content, Is.Null, "There should be no app");
    }

    [Test]
    public async Task RegisterNewAppWithDriveAndPermissions()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var name = "API TestApp";

        var targetDrive1 = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(targetDrive1, "Drive 1 for Circle Test", allowAnonymousReads: false);

        var dgr1 = new DriveGrantRequest
        {
            PermissionedDrive = new PermissionedDrive
            {
                Drive = targetDrive1,
                Permission = DrivePermission.ReadWrite
            }
        };

        var dgr2 = new DriveGrantRequest
        {
            PermissionedDrive = new PermissionedDrive
            {
                Drive = targetDrive1,
                Permission = DrivePermission.Write
            }
        };

        var circle1Id = await CreateCircleWithDrive(owner, "Circle 1",
            [PermissionKeys.ReadCircleMembership, PermissionKeys.ReadConnections],
            [new PermissionedDrive { Drive = targetDrive1, Permission = DrivePermission.Read }]);

        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();
        var request = new AppRegistrationRequest
        {
            AppId = applicationId,
            AppSlug = OwnerAdmin.SlugFor(applicationId),
            Name = name,
            Drives = new List<DriveGrantRequest> { dgr1, dgr2 },
            PermissionSet = new PermissionSet(new List<int>
                { PermissionKeys.ReadCircleMembership, PermissionKeys.ReadConnections }),
            AuthorizedCircles = new List<Guid> { circle1Id },
            CircleMemberPermissionGrant = new PermissionSetGrantRequest
            {
                Drives = new List<DriveGrantRequest> { dgr2 },
                PermissionSet = new PermissionSet(new List<int> { PermissionKeys.ReadConnections })
            }
        };

        var response = await svc.RegisterApp(request);

        Assert.That(response.IsSuccessStatusCode, Is.True, $"Failed status code.  Value was {response.StatusCode}");
        Assert.That(response.Content, Is.Not.Null);

        var savedApp = await GetSampleApp(owner, applicationId);
        Assert.That(savedApp.AppId.Value, Is.EqualTo(applicationId));
        Assert.That(savedApp.Name, Is.EqualTo(request.Name));

        Assert.That(savedApp.AuthorizedCircles, Is.EquivalentTo(request.AuthorizedCircles));

        Assert.That(savedApp.Grant.DriveGrants.Select(d => d.PermissionedDrive).ToList(),
            Is.EquivalentTo(request.Drives.Select(p => p.PermissionedDrive)));
        Assert.That(savedApp.Grant.PermissionSet, Is.EqualTo(request.PermissionSet));

        Assert.That(savedApp.CircleMemberPermissionSetGrantRequest.Drives.Select(d => d.PermissionedDrive).ToList(),
            Is.EquivalentTo(request.CircleMemberPermissionGrant.Drives.Select(p => p.PermissionedDrive).ToList()));
        Assert.That(savedApp.CircleMemberPermissionSetGrantRequest.PermissionSet,
            Is.EqualTo(request.CircleMemberPermissionGrant.PermissionSet));
    }

    [Test]
    public async Task RevokeAppRegistration()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();

        await AddSampleAppNoDrive(owner, appId, "API Tests Sample App-revoke", "photos.odin.earth");

        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();
        var revokeResponse = await svc.RevokeApp(new GetAppRequest { AppId = appId });

        Assert.That(revokeResponse.IsSuccessStatusCode, Is.True);
        Assert.That(revokeResponse.Content?.Success, Is.True);

        var savedApp = await GetSampleApp(owner, appId);
        Assert.That(savedApp.IsRevoked, Is.True);
    }

    [Test]
    public async Task RegisterAppOnClient()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        await AddSampleAppNoDrive(owner, appId, "API Tests Sample App-reg-app-device", "app.somewhere.org");

        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();

        var clientPrivateKey = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
        var clientKeyPair = new EccFullKeyData(clientPrivateKey, EccKeySize.P384, 1);

        var regResponse = await svc.RegisterAppOnClientUsingEcc(new AppClientRegistrationRequest
        {
            AppId = appId,
            JwkBase64UrlPublicKey = clientKeyPair.PublicKeyJwkBase64Url(),
            ClientFriendlyName = "Some phone"
        });
        Assert.That(regResponse.IsSuccessStatusCode, Is.True);

        var reply = regResponse.Content;
        Assert.That(reply, Is.Not.Null);

        var remotePublicKey = EccPublicKeyData.FromJwkBase64UrlPublicKey(reply.ExchangePublicKeyJwkBase64Url);
        var remoteSalt = Convert.FromBase64String(reply.ExchangeSalt64);

        var exchangeSecret = clientKeyPair.GetEcdhSharedSecret(clientPrivateKey, remotePublicKey, remoteSalt);
        var exchangeSecretDigest = SHA256.Create().ComputeHash(exchangeSecret.GetKey()).ToBase64();
        Assert.That(reply.EncryptionVersion, Is.EqualTo(1));

        var youAuthResponse = await svc.ExchangeDigestForToken(new YouAuthTokenRequest
        {
            SecretDigest = exchangeSecretDigest
        });

        var token = youAuthResponse.Content;
        Assert.That(token, Is.Not.Null);

        Assert.That(token.Base64SharedSecretCipher, Is.Not.Null.And.Not.Empty);
        Assert.That(token.Base64SharedSecretIv, Is.Not.Null.And.Not.Empty);
        Assert.That(token.Base64ClientAuthTokenCipher, Is.Not.Null.And.Not.Empty);
        Assert.That(token.Base64ClientAuthTokenIv, Is.Not.Null.And.Not.Empty);

        var sharedSecretCipher = Convert.FromBase64String(token.Base64SharedSecretCipher!);
        var sharedSecretIv = Convert.FromBase64String(token.Base64SharedSecretIv!);
        var sharedSecret = AesCbc.Decrypt(sharedSecretCipher, exchangeSecret, sharedSecretIv);
        Assert.That(sharedSecret, Is.Not.Null.And.Not.Empty);

        var clientAuthTokenCipher = Convert.FromBase64String(token.Base64ClientAuthTokenCipher!);
        var clientAuthTokenIv = Convert.FromBase64String(token.Base64ClientAuthTokenIv!);
        var clientAuthTokenBytes = AesCbc.Decrypt(clientAuthTokenCipher, exchangeSecret, clientAuthTokenIv);
        Assert.That(clientAuthTokenBytes, Is.Not.Null.And.Not.Empty);

        var authToken = ClientAuthenticationToken.FromPortableBytes(clientAuthTokenBytes);
        var cat = new ClientAccessToken
        {
            Id = authToken.Id,
            AccessTokenHalfKey = authToken.AccessTokenHalfKey,
            ClientTokenType = authToken.ClientTokenType,
            SharedSecret = sharedSecret.ToSensitiveByteArray()
        };

        Assert.That(cat.Id, Is.Not.EqualTo(Guid.Empty));
        Assert.That(cat.AccessTokenHalfKey, Is.Not.Null);
        Assert.That(cat.AccessTokenHalfKey.GetKey().Length, Is.EqualTo(16));
        Assert.That(cat.AccessTokenHalfKey.IsSet(), Is.True);
        Assert.That(cat.IsValid(), Is.True);

        Assert.That(cat.SharedSecret, Is.Not.Null);
        Assert.That(cat.SharedSecret.GetKey().Length, Is.EqualTo(16));
    }

    [Test]
    public async Task UpdateAppPermissions()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var name = "API TestApp";

        var targetDrive1 = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(targetDrive1, "Drive 1 for Circle Test", allowAnonymousReads: false);

        var dgr1 = new DriveGrantRequest
        {
            PermissionedDrive = new PermissionedDrive
            {
                Drive = targetDrive1,
                Permission = DrivePermission.ReadWrite
            }
        };

        var dgr2 = new DriveGrantRequest
        {
            PermissionedDrive = new PermissionedDrive
            {
                Drive = targetDrive1,
                Permission = DrivePermission.Write
            }
        };

        var dgr3 = new DriveGrantRequest
        {
            PermissionedDrive = new PermissionedDrive
            {
                Drive = targetDrive1,
                Permission = DrivePermission.ReadWrite
            }
        };

        var circle1Id = await CreateCircleWithDrive(owner, "Circle 1",
            [PermissionKeys.ReadCircleMembership, PermissionKeys.ReadConnections],
            [new PermissionedDrive { Drive = targetDrive1, Permission = DrivePermission.Read }]);

        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();
        var request = new AppRegistrationRequest
        {
            AppId = applicationId,
            AppSlug = OwnerAdmin.SlugFor(applicationId),
            Name = name,
            Drives = new List<DriveGrantRequest> { dgr1, dgr2 },
            PermissionSet = new PermissionSet(new List<int>
                { PermissionKeys.ReadCircleMembership, PermissionKeys.ReadConnections }),
            AuthorizedCircles = new List<Guid> { circle1Id },
            CircleMemberPermissionGrant = new PermissionSetGrantRequest
            {
                Drives = new List<DriveGrantRequest> { dgr2 },
                PermissionSet = new PermissionSet(new List<int> { PermissionKeys.ReadConnections })
            },
        };

        var response = await svc.RegisterApp(request);

        Assert.That(response.IsSuccessStatusCode, Is.True, $"Failed status code.  Value was {response.StatusCode}");
        Assert.That(response.Content, Is.Not.Null);

        var savedApp = await GetSampleApp(owner, applicationId);
        Assert.That(savedApp.AppId.Value, Is.EqualTo(applicationId));
        Assert.That(savedApp.Name, Is.EqualTo(request.Name));

        Assert.That(savedApp.AuthorizedCircles, Is.EquivalentTo(request.AuthorizedCircles));

        Assert.That(savedApp.Grant.DriveGrants.Select(d => d.PermissionedDrive).ToList(),
            Is.EquivalentTo(request.Drives.Select(p => p.PermissionedDrive)));
        Assert.That(savedApp.Grant.PermissionSet, Is.EqualTo(request.PermissionSet));

        Assert.That(savedApp.CircleMemberPermissionSetGrantRequest.Drives.Select(d => d.PermissionedDrive).ToList(),
            Is.EquivalentTo(request.CircleMemberPermissionGrant.Drives.Select(p => p.PermissionedDrive).ToList()));
        Assert.That(savedApp.CircleMemberPermissionSetGrantRequest.PermissionSet,
            Is.EqualTo(request.CircleMemberPermissionGrant.PermissionSet));

        var updateRequest = new UpdateAppPermissionsRequest
        {
            AppId = applicationId,
            PermissionSet = new PermissionSet(new List<int> { PermissionKeys.ReadConnectionRequests }),
            Drives = new List<DriveGrantRequest> { dgr3 }
        };

        await svc.UpdateAppPermissions(updateRequest);

        var updatedApp = await GetSampleApp(owner, applicationId);
        // be sure the permissions are updated
        Assert.That(updatedApp.Grant.DriveGrants.Select(d => d.PermissionedDrive).ToList(),
            Is.EquivalentTo(updateRequest.Drives.Select(p => p.PermissionedDrive)));
        Assert.That(updatedApp.Grant.PermissionSet, Is.EqualTo(updateRequest.PermissionSet));

        // be sure the other fields did not change
        Assert.That(updatedApp.AuthorizedCircles, Is.EquivalentTo(request.AuthorizedCircles));
        Assert.That(updatedApp.CircleMemberPermissionSetGrantRequest.Drives.Select(d => d.PermissionedDrive).ToList(),
            Is.EquivalentTo(request.CircleMemberPermissionGrant.Drives.Select(p => p.PermissionedDrive).ToList()));
        Assert.That(updatedApp.CircleMemberPermissionSetGrantRequest.PermissionSet,
            Is.EqualTo(request.CircleMemberPermissionGrant.PermissionSet));
    }

    [Test]
    public async Task UpdateAuthorizedCircles()
    {
        var owner = await LoginAsOwner();
        var applicationId = Guid.NewGuid();
        var name = "API TestApp";

        var targetDrive1 = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(targetDrive1, "Drive 1 for Circle Test", allowAnonymousReads: false);

        var dgr1 = new DriveGrantRequest
        {
            PermissionedDrive = new PermissionedDrive
            {
                Drive = targetDrive1,
                Permission = DrivePermission.ReadWrite
            }
        };

        var dgr2 = new DriveGrantRequest
        {
            PermissionedDrive = new PermissionedDrive
            {
                Drive = targetDrive1,
                Permission = DrivePermission.Write
            }
        };

        var dgr3 = new DriveGrantRequest
        {
            PermissionedDrive = new PermissionedDrive
            {
                Drive = targetDrive1,
                Permission = DrivePermission.ReadWrite
            }
        };

        var circle1Id = await CreateCircleWithDrive(owner, "Circle 1",
            [PermissionKeys.ReadCircleMembership, PermissionKeys.ReadConnections],
            [new PermissionedDrive { Drive = targetDrive1, Permission = DrivePermission.Read }]);

        var circle2Id = await CreateCircleWithDrive(owner, "Circle 2",
            [PermissionKeys.ReadConnections],
            [new PermissionedDrive { Drive = targetDrive1, Permission = DrivePermission.Write }]);

        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();
        var request = new AppRegistrationRequest
        {
            AppId = applicationId,
            AppSlug = OwnerAdmin.SlugFor(applicationId),
            Name = name,
            Drives = new List<DriveGrantRequest> { dgr1, dgr2 },
            PermissionSet = new PermissionSet(new List<int>
                { PermissionKeys.ReadCircleMembership, PermissionKeys.ReadConnections }),
            AuthorizedCircles = new List<Guid> { circle1Id },
            CircleMemberPermissionGrant = new PermissionSetGrantRequest
            {
                Drives = new List<DriveGrantRequest> { dgr2 },
                PermissionSet = new PermissionSet(new List<int> { PermissionKeys.ReadConnections })
            }
        };

        var response = await svc.RegisterApp(request);

        Assert.That(response.IsSuccessStatusCode, Is.True, $"Failed status code.  Value was {response.StatusCode}");
        Assert.That(response.Content, Is.Not.Null);

        var savedApp = await GetSampleApp(owner, applicationId);
        Assert.That(savedApp.AppId.Value, Is.EqualTo(applicationId));
        Assert.That(savedApp.Name, Is.EqualTo(request.Name));

        Assert.That(savedApp.AuthorizedCircles, Is.EquivalentTo(request.AuthorizedCircles));

        Assert.That(savedApp.Grant.DriveGrants.Select(d => d.PermissionedDrive).ToList(),
            Is.EquivalentTo(request.Drives.Select(p => p.PermissionedDrive)));
        Assert.That(savedApp.Grant.PermissionSet, Is.EqualTo(request.PermissionSet));

        Assert.That(savedApp.CircleMemberPermissionSetGrantRequest.Drives.Select(d => d.PermissionedDrive).ToList(),
            Is.EquivalentTo(request.CircleMemberPermissionGrant.Drives.Select(p => p.PermissionedDrive).ToList()));
        Assert.That(savedApp.CircleMemberPermissionSetGrantRequest.PermissionSet,
            Is.EqualTo(request.CircleMemberPermissionGrant.PermissionSet));

        var updateRequest = new UpdateAuthorizedCirclesRequest
        {
            AppId = applicationId,
            AuthorizedCircles = new List<Guid> { circle2Id },
            CircleMemberPermissionGrant = new PermissionSetGrantRequest
            {
                PermissionSet = new PermissionSet(new List<int> { PermissionKeys.ReadConnectionRequests }),
                Drives = new List<DriveGrantRequest> { dgr3 }
            }
        };

        await svc.UpdateAuthorizedCircles(updateRequest);

        var updatedApp = await GetSampleApp(owner, applicationId);
        // be sure the permissions are updated
        Assert.That(updatedApp.AuthorizedCircles, Is.EquivalentTo(updateRequest.AuthorizedCircles));
        Assert.That(updatedApp.CircleMemberPermissionSetGrantRequest.Drives.Select(d => d.PermissionedDrive).ToList(),
            Is.EquivalentTo(updateRequest.CircleMemberPermissionGrant.Drives.Select(p => p.PermissionedDrive).ToList()));
        Assert.That(updatedApp.CircleMemberPermissionSetGrantRequest.PermissionSet,
            Is.EqualTo(updateRequest.CircleMemberPermissionGrant.PermissionSet));

        // be sure the other fields did not change
        Assert.That(updatedApp.Grant.DriveGrants.Select(d => d.PermissionedDrive).ToList(),
            Is.EquivalentTo(request.Drives.Select(p => p.PermissionedDrive)));
        Assert.That(updatedApp.Grant.PermissionSet, Is.EqualTo(request.PermissionSet));
    }

    // -------------------------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------------------------

    /// <summary>
    /// The V1 app-management Refit surface as the logged-in owner. Unlike <c>owner.Admin</c>, this
    /// hands back the raw <c>ApiResponse</c>, which the refusal tests here need.
    /// </summary>

    private static async Task<RedactedAppRegistration> AddSampleAppNoDrive(
        OwnerSession owner, Guid applicationId, string name, string corsHostName)
    {
        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();
        var request = new AppRegistrationRequest
        {
            AppId = applicationId,
            AppSlug = OwnerAdmin.SlugFor(applicationId),
            Name = name,
            PermissionSet = null,
            Drives = null,
            CorsHostName = corsHostName
        };

        var response = await svc.RegisterApp(request);

        Assert.That(response.IsSuccessStatusCode, Is.True, $"Failed status code.  Value was {response.StatusCode}");
        var appReg = response.Content;
        Assert.That(appReg, Is.Not.Null);

        var savedApp = await GetSampleApp(owner, applicationId);
        Assert.That(savedApp.AppId.Value, Is.EqualTo(applicationId));
        Assert.That(savedApp.Name, Is.EqualTo(request.Name));
        Assert.That(savedApp.CorsHostName, Is.EqualTo(request.CorsHostName));

        return appReg;
    }

    private static async Task<RedactedAppRegistration> GetSampleApp(OwnerSession owner, Guid appId)
    {
        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();
        var appResponse = await svc.GetRegisteredApp(new GetAppRequest { AppId = appId });
        Assert.That(appResponse.IsSuccessStatusCode, Is.True, $"Could not retrieve the app {appId}");
        Assert.That(appResponse.Content, Is.Not.Null, $"Could not retrieve the app {appId}");
        return appResponse.Content;
    }

    private static async Task UpdateAppPermissions(OwnerSession owner, Guid appId, PermissionSetGrantRequest grant)
    {
        var svc = owner.RefitFor<IRefitOwnerAppRegistration>();
        await svc.UpdateAppPermissions(new UpdateAppPermissionsRequest
        {
            AppId = appId,
            Drives = grant.Drives,
            PermissionSet = grant.PermissionSet
        });
    }

    /// <summary>
    /// Creates a circle granting <paramref name="drives"/> and <paramref name="permissionKeys"/>, and
    /// returns its id -- the app registrations below only ever need the id to authorize.
    /// </summary>
    private static async Task<Guid> CreateCircleWithDrive(
        OwnerSession owner, string circleName, List<int> permissionKeys, List<PermissionedDrive> drives)
    {
        var circleId = Guid.NewGuid();
        await owner.Admin.CreateCircle(circleId, circleName, new PermissionSetGrantRequest
        {
            Drives = drives.Select(d => new DriveGrantRequest { PermissionedDrive = d }).ToList(),
            PermissionSet = new PermissionSet(permissionKeys)
        });
        return circleId;
    }
}
