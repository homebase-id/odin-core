#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Odin.Core.Cryptography.Crypto;
using Odin.Hosting.Controllers.OwnerToken.AppManagement;
using Odin.Hosting.Controllers.OwnerToken.Drive;
using Odin.Hosting.Tests._Universal.ApiClient.Owner.DriveManagement;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Apps;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.OwnerConsole;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Configuration.VersionUpgrade;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.JobManagement;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;

namespace Odin.Hosting.Tests.V2.AppUninstall;

/// <summary>
/// Uninstalling a pre-installed app, or one installed on demand (#2138): its drives, circles and registration
/// go, no other app or circle keeps a grant on its drives, an upgrade doesn't bring it back, and registering it again
/// does.  The core apps are still refused, and so is deleting a system drive or a built-in circle any other way.
/// </summary>
[TestFixture]
public class PreinstalledAppUninstallTests : V2Fixture
{
    /// <summary>
    /// The identities stand for ones made before the Chat drive was created Private (#2418): each keeps the Server Share
    /// Chat drive setup made, with the Chat circle and the Chat app's registration.
    /// </summary>
    protected override bool IdentitiesHaveAnOlderIdentitysChatDrive => true;

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    private static readonly Guid[] PreinstalledAppIds =
    [
        EmailApp.AppId,
        LocationApp.AppId,
        MomentsApp.AppId,
        WebDropApp.AppId,
        VaultApp.AppId,
        FilesyncApp.AppId,
        PhotosApp.AppId,
    ];

    private static readonly Guid[] CoreAppIds =
    [
        ChatApp.AppId,
        ContactsApp.AppId,
        FeedApp.AppId,
        HomePageApp.AppId,
        RecoveryApp.AppId,
        SystemApp.AppId,
    ];

    /// <summary>Every drive a known app owns.</summary>
    private static readonly CreateDriveRequest[] KnownDrives = [..PlatformApps.AllDrives];

    /// <summary>
    /// A new app has to be put on one list or the other here, so whether the owner may remove it is decided, not
    /// defaulted.
    /// </summary>
    [Test]
    public void EveryProvisionedAppIsEitherCoreOrPreinstalled()
    {
        Assert.That(CoreApps.Apps.Select(a => a.AppId), Is.EquivalentTo(CoreAppIds));
        Assert.That(PreinstalledApps.Apps.Select(a => a.AppId),
            Is.EquivalentTo(PreinstalledAppIds));
        Assert.That(PlatformApps.Provisioned.Select(a => a.AppId), Is.EquivalentTo(CoreAppIds.Concat(PreinstalledAppIds)
            ));
        Assert.That(KnownApps.Apps.All(a => Reserved.IsOptionalPlatformApp(a.AppId)), Is.True, "every app installed on demand is optional");

        Assert.That(PreinstalledAppIds.All(PreinstalledApps.Contains), Is.True);
        Assert.That(PreinstalledAppIds.All(Provisioner.IsProvisioned), Is.True);
        Assert.That(CoreAppIds.Any(Reserved.IsOptionalPlatformApp), Is.False);
        Assert.That(CoreAppIds.All(Reserved.IsSystemApp), Is.True);
        Assert.That(PreinstalledAppIds.Any(Reserved.IsSystemApp), Is.False);
    }

    [TestCaseSource(nameof(CoreAppIds))]
    public async Task ACoreAppIsStillRefused(Guid appId)
    {
        var owner = await LoginAsOwner();
        Assert.That(await owner.Admin.Uninstall(appId), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await owner.Admin.IsAppRegistered(appId), Is.True);
    }

    /// <summary>A core app can't be revoked either, on the owner's V1 route or the V2 one.</summary>
    [TestCaseSource(nameof(CoreAppIds))]
    public async Task ACoreAppCannotBeRevoked(Guid appId)
    {
        var owner = await LoginAsOwner();
        var byId = new GetAppRequest { AppId = appId };

        Assert.That((await owner.RefitFor<IRefitOwnerAppRegistration>().RevokeApp(byId)).StatusCode,
            Is.EqualTo(HttpStatusCode.BadRequest), "V1");
        Assert.That((await owner.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>().RevokeApp(byId)).StatusCode,
            Is.EqualTo(HttpStatusCode.BadRequest), "V2");
        Assert.That(await owner.Admin.IsAppRevoked(appId), Is.False);
    }

    [Test]
    public async Task AnAppThatIsNotCoreCanStillBeRevokedAndRestored()
    {
        var owner = await LoginAsOwner();
        var appId = MomentsApp.AppId;
        await InstallAsTheOwnerHasItAsync(owner, appId);
        var byId = new GetAppRequest { AppId = appId };
        var v1 = owner.RefitFor<IRefitOwnerAppRegistration>();
        var v2 = owner.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>();

        Assert.That((await v1.RevokeApp(byId)).IsSuccessStatusCode, Is.True, "V1 revoke");
        Assert.That(await owner.Admin.IsAppRevoked(appId), Is.True, "V1 revoke");
        Assert.That((await v1.RemoveAppRevocation(byId)).IsSuccessStatusCode, Is.True, "V1 allow");
        Assert.That(await owner.Admin.IsAppRevoked(appId), Is.False, "V1 allow");

        Assert.That((await v2.RevokeApp(byId)).IsSuccessStatusCode, Is.True, "V2 revoke");
        Assert.That(await owner.Admin.IsAppRevoked(appId), Is.True, "V2 revoke");
        Assert.That((await v2.AllowApp(byId)).IsSuccessStatusCode, Is.True, "V2 allow");
        Assert.That(await owner.Admin.IsAppRevoked(appId), Is.False, "V2 allow");
    }

    /// <summary>A core app revoked before revoking one was refused can be restored, on either route.</summary>
    [Test]
    public async Task ACoreAppRevokedEarlierCanStillBeRestored()
    {
        var owner = await LoginAsOwner();
        var appId = ChatApp.AppId;
        var byId = new GetAppRequest { AppId = appId };
        var (scope, _) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();

        await registrations.MarkRevokedAsync(appId);
        Assert.That((await owner.RefitFor<IRefitOwnerAppRegistration>().RemoveAppRevocation(byId)).IsSuccessStatusCode,
            Is.True, "V1 allow");
        Assert.That(await owner.Admin.IsAppRevoked(appId), Is.False, "V1 allow");

        await registrations.MarkRevokedAsync(appId);
        Assert.That((await owner.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>().AllowApp(byId)).IsSuccessStatusCode,
            Is.True, "V2 allow");
        Assert.That(await owner.Admin.IsAppRevoked(appId), Is.False, "V2 allow");
    }

    [TestCaseSource(nameof(PreinstalledAppIds))]
    public async Task AnUninstalledProvisionedAppIsGoneAndStaysGoneAcrossTheUpgrades(Guid appId)
    {
        var owner = await LoginAsOwner();
        await InstallAsTheOwnerHasItAsync(owner, appId);
        var (scope, ctx) = await MigrationContextAsync(owner);
        Assert.That(await scope.Resolve<IDriveManager>().GetDrivesByAppIdAsync(appId, ctx), Is.Not.Empty,
            "arrange: the app owns no drive");

        Assert.That(await owner.Admin.Uninstall(appId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await owner.Admin.IsAppRegistered(appId), Is.False);
        await AssertGoneAsync(owner, appId, "after the uninstall");

        await RunTheWholeLadderAsync(owner);
        await scope.Resolve<Provisioner>().EnsureAllAsync(ctx);

        Assert.That(await owner.Admin.IsAppRegistered(appId), Is.False, "the upgrade registered it again");
        await AssertGoneAsync(owner, appId, "after the upgrade");
        Assert.That((await scope.Resolve<Provisioner>().GetMissingZeroKnowledgeDrivesAsync()).Any(d => d.AppId == appId),
            Is.False, "the owner's browser is asked to create its drive");
    }

    /// <summary>
    /// Installed again, an app gets the drives and circles its install request defines, made as the request says: the
    /// server doesn't fill in from a definition of its own, and doesn't ask the owner's browser for a drive afterwards.
    /// </summary>
    [TestCaseSource(nameof(PreinstalledAppIds))]
    public async Task ReinstallingAnUninstalledAppMakesTheDrivesAndCirclesItsInstallDefines(Guid appId)
    {
        var (owner, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await InstallAsTheOwnerHasItAsync(owner, appId);
        Assert.That(await owner.Admin.Uninstall(appId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));
        await RunPurgeAsync(owner);

        var ownDrives = AppInstalls.OwnDrivesOf(appId, zkMasterKey);
        var install = await InstallAsItsDefinitionSaysAsync(owner, appId, ownDrives);
        Assert.That(install.StatusCode, Is.EqualTo(HttpStatusCode.OK), install.Error?.Content);

        var (scope, ctx) = await MigrationContextAsync(owner);
        var driveManager = scope.Resolve<IDriveManager>();
        foreach (var asked in ownDrives)
        {
            var drive = await driveManager.GetDriveAsync(asked.TargetDrive.Alias);
            Assert.That(drive, Is.Not.Null, $"{asked.Name} was not made");
            Assert.That((drive!.AppId, drive.SharingModel, drive.OwnerOnly), Is.EqualTo((appId, asked.SharingModel, asked.OwnerOnly)),
                $"{asked.Name} isn't as the install asked");
        }

        Assert.That((await scope.Resolve<Provisioner>().GetMissingZeroKnowledgeDrivesAsync()).Select(d => d.AppId),
            Does.Not.Contain(appId), "the owner's browser is asked for a drive the install made");

        var circles = (await scope.Resolve<CircleDefinitionService>().GetCirclesAsync())
            .Where(c => c.AppId == appId).Select(c => c.Slug.ToString());
        Assert.That(circles, Is.EquivalentTo(AppInstalls.CirclesOf(appId).Select(c => c.Slug.ToString())), "not the circles the install declared");

        // Chat isn't given grants on the app's drives: its client asks for them
        var chat = (await scope.Resolve<IAppRegistrationService>().GetAppRegistration(ChatApp.AppId, ctx))!;
        var made = ownDrives.Select(d => d.TargetDrive).ToList();
        Assert.That(chat.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive).Where(made.Contains), Is.Empty,
            "the install gave Chat a grant on the app's drive");

        await scope.Resolve<Provisioner>().EnsureAllAsync(ctx);
        Assert.That(await owner.Admin.IsAppRegistered(appId), Is.True);
    }

    /// <summary>
    /// Until its drive's purge ends, the drive can't be made again, so the install is refused with that reason, and the
    /// app stays uninstalled: no upgrade brings it back in the meantime.
    /// </summary>
    [Test]
    public async Task ReinstallingWhileItsDriveIsStillBeingDeletedIsRefusedAndLeavesItUninstalled()
    {
        var owner = await LoginAsOwner();
        var appId = MomentsApp.AppId;
        Assert.That(await owner.Admin.Uninstall(appId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));

        var refused = await InstallAsItsDefinitionSaysAsync(owner, appId, AppInstalls.OwnDrivesOf(appId));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the drive is still being purged");
        Assert.That(refused.Error?.Content, Does.Contain("being removed in the background"));

        var (scope, ctx) = await MigrationContextAsync(owner);
        var provisioner = scope.Resolve<Provisioner>();
        await RunPurgeAsync(owner);
        await provisioner.EnsureAllAsync(ctx);
        Assert.That(await owner.Admin.IsAppRegistered(appId), Is.False, "the failed install left it to the provisioner");
        Assert.That(await scope.Resolve<IDriveManager>().GetDriveAsync(MomentsApp.MomentsDrive.Alias), Is.Null);

        var install = await InstallAsItsDefinitionSaysAsync(owner, appId, AppInstalls.OwnDrivesOf(appId));
        Assert.That(install.StatusCode, Is.EqualTo(HttpStatusCode.OK), install.Error?.Content);
        Assert.That(await scope.Resolve<IDriveManager>().GetDriveAsync(MomentsApp.MomentsDrive.Alias), Is.Not.Null);
    }

    /// <summary>
    /// A browser-made drive (Vault) of an uninstalled app can't be created by hand, so no system drive is left without its
    /// app.  Installing the app again makes it, with its keys from the owner's browser, as the install defines it.
    /// </summary>
    [Test]
    public async Task AnUninstalledAppsPrivateDriveComesWithItsInstallAsTheInstallDefinesIt()
    {
        var (owner, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await ZkOwnerSteps.CreateMissingDrivesAsync(owner, zkMasterKey);
        Assert.That(await owner.Admin.Uninstall(VaultApp.AppId, deleteOwnedCirclesAndDrives: true),
            Is.EqualTo(HttpStatusCode.OK));

        // Its drive is still being purged, which can't be made again yet, so the install waits for that
        var tooSoon = await InstallAsItsDefinitionSaysAsync(owner, VaultApp.AppId, AppInstalls.OwnDrivesOf(VaultApp.AppId, zkMasterKey));
        Assert.That(tooSoon.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "installed while its drive is purged");
        await RunPurgeAsync(owner);

        var vault = PlatformApps.BrowserMadeDrives.Single(d => d.AppId == VaultApp.AppId);
        var keys = ZkBrowser.MakeDriveKeys(vault.TargetDrive.Alias, zkMasterKey);
        var refused = await owner.Admin.TryCreateDrive(vault.TargetDrive, vault.Name, allowAnonymousReads: false,
            appId: vault.AppId, driveSlug: vault.DriveSlug, driveTypeSlug: vault.DriveTypeSlug, sharingModel: vault.SharingModel,
            zkKeys: keys.Request);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a Vault drive was made without its app");

        await AssertInstalledAsItsRequestDefinesAsync(owner, zkMasterKey);
    }

    /// <summary>
    /// What the install's own drives are for: a pre-installed app whose private drive this identity never had, so it was
    /// never registered.  Making the drive first registered the app from the server's definition, and the install's own
    /// registration was then refused (already registered).  Now it is one call, and the request decides.
    /// </summary>
    [Test]
    public async Task APreinstalledAppNeverRegisteredIsInstalledInOneCallAsItsInstallDefinesIt()
    {
        var (owner, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        Assert.That(await owner.Admin.IsAppRegistered(VaultApp.AppId), Is.False, "arrange: Vault is registered");

        await AssertInstalledAsItsRequestDefinesAsync(owner, zkMasterKey, askedSlug: "my-vault");
    }

    // Installs Vault with a drive named otherwise than the server's definition, and checks the request is what was made
    private async Task AssertInstalledAsItsRequestDefinesAsync(OwnerSession owner, byte[] zkMasterKey, string? askedSlug = null)
    {
        var ownDrives = AppInstalls.OwnDrivesOf(VaultApp.AppId, zkMasterKey);
        ownDrives.Single().Name = "My vault";
        var install = await InstallAsItsDefinitionSaysAsync(owner, VaultApp.AppId, ownDrives, askedSlug);
        Assert.That(install.StatusCode, Is.EqualTo(HttpStatusCode.OK), install.Error?.Content);

        var (scope, ctx) = await MigrationContextAsync(owner);
        var drive = await scope.Resolve<IDriveManager>().GetDriveAsync(VaultApp.VaultDrive.Alias);
        Assert.That((drive?.Name, drive?.SharingModel, drive?.OwnerOnly),
            Is.EqualTo(("My vault", ownDrives.Single().SharingModel, ownDrives.Single().OwnerOnly)), "not the drive the install asked for");

        var registrations = scope.Resolve<IAppRegistrationService>();
        var registration = await registrations.GetAppRegistration(VaultApp.AppId, ctx);
        Assert.That(registration!.AppSlug.ToString(), Is.EqualTo(askedSlug ?? "vault"), "not at the slug the install asked for");
        Assert.That(registration!.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive), Does.Contain(VaultApp.VaultDrive),
            "the Vault app wasn't granted its drive");
        // Whether an install gives Chat its declared grant on the app's drive: Chat declares none on Vault now, so
        // AReinstallKeepsWhatTheInstallAskedForAtItsSlugAndChatIsGivenNothing checks it on Moments

        var circles = scope.Resolve<CircleDefinitionService>();
        var circle = await circles.GetCircleByAppSlugAsync(VaultApp.AppId, VaultApp.VaultCircle.Slug);
        Assert.That(circle?.Id.Value, Is.EqualTo(VaultApp.VaultCircle.Id.Value), "not under the id the install declared");
        Assert.That(Reserved.IsTreeDeclaredCircle(circle!), Is.True, "the app's declared circle isn't known as the tree's");
        Assert.That((await scope.Resolve<Provisioner>().GetMissingZeroKnowledgeDrivesAsync()).Select(d => d.AppId),
            Does.Not.Contain(VaultApp.AppId), "the owner's browser is asked for the Vault drive");
    }

    /// <summary>
    /// Installed again, an app has what its install asked for, at the slug it asked for; Chat, revoked meanwhile, stays
    /// revoked and is given nothing on the returning drive.
    /// </summary>
    [Test]
    public async Task AReinstallKeepsWhatTheInstallAskedForAtItsSlugAndChatIsGivenNothing()
    {
        var owner = await LoginAsOwner();
        var appId = MomentsApp.AppId;
        Assert.That(await owner.Admin.Uninstall(appId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));
        await RunPurgeAsync(owner);
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();
        await registrations.MarkRevokedAsync(ChatApp.AppId);

        await owner.Admin.RegisterApp(appId, new PermissionSetGrantRequest(), appSlug: new Odin.Core.OdinSlug("my-moments"),
            ownDrives: AppInstalls.OwnDrivesOf(appId));

        var moments = (await registrations.GetAppRegistration(appId, ctx))!;
        Assert.That(moments.AppSlug.ToString(), Is.EqualTo("my-moments"), "not at the slug the install asked for");
        Assert.That(moments.Grant.DriveGrants, Is.Empty, "given grants its install didn't ask for");

        var chat = (await registrations.GetAppRegistration(ChatApp.AppId, ctx))!;
        Assert.That(chat.IsRevoked, Is.True, "the install lifted Chat's revocation");
        Assert.That(chat.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive), Does.Not.Contain(MomentsApp.MomentsDrive),
            "the install gave Chat a grant on the returning drive");
    }

    [Test]
    public async Task AnUninstalledAppsCircleCanNotBeCreated()
    {
        var owner = await LoginAsOwner();
        Assert.That(await owner.Admin.Uninstall(MomentsApp.AppId, deleteOwnedCirclesAndDrives: true),
            Is.EqualTo(HttpStatusCode.OK));

        var (scope, _) = await MigrationContextAsync(owner);
        var refused = Assert.ThrowsAsync<Odin.Core.Exceptions.OdinClientException>(() =>
            scope.Resolve<CircleDefinitionService>().CreateAsync(new CreateCircleRequest
            {
                Id = Guid.NewGuid(), Name = "after Moments", Slug = new Odin.Core.OdinSlug("after-moments"),
                AppId = MomentsApp.AppId, DriveGrants = [],
                Permissions = new Odin.Services.Authorization.Permissions.PermissionSet(Odin.Services.Authorization.Permissions.PermissionKeys.ReadCircleMembership)
            }));
        Assert.That(refused!.ErrorCode, Is.EqualTo(Odin.Core.Exceptions.OdinClientErrorCode.OwningAppUninstalled));
    }

    [Test]
    public async Task AnUninstalledAppsServerMadeDriveCanNotBeCreatedByHand()
    {
        var owner = await LoginAsOwner();
        Assert.That(await owner.Admin.Uninstall(MomentsApp.AppId, deleteOwnedCirclesAndDrives: true),
            Is.EqualTo(HttpStatusCode.OK));
        await RunPurgeAsync(owner);

        var moments = PlatformApps.DriveDefinition(MomentsApp.MomentsDrive);
        var refused = await owner.Admin.TryCreateDrive(moments.TargetDrive, moments.Name, allowAnonymousReads: false,
            appId: moments.AppId, driveSlug: moments.DriveSlug, driveTypeSlug: moments.DriveTypeSlug);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a Moments drive was made without its app");

        var another = await owner.Admin.TryCreateDrive(TargetDrive.NewTargetDrive(), "another", allowAnonymousReads: false,
            appId: MomentsApp.AppId, driveSlug: new Odin.Core.OdinSlug("another"),
            driveTypeSlug: new Odin.Core.OdinSlug("another"));
        Assert.That(another.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a drive was made for the uninstalled app");
    }

    /// <summary>A core circle the owner moved onto an optional app doesn't go with it: the tree says whose it is.</summary>
    [Test]
    public async Task ACoreCircleMovedOntoAnOptionalAppIsNotDeletedWithIt()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        await scope.Resolve<CircleNetworkService>().ReassignCircleOwningAppAsync(ChatApp.ChatCircle.Id,
            MomentsApp.AppId, ctx);

        Assert.That(await owner.Admin.Uninstall(MomentsApp.AppId, deleteOwnedCirclesAndDrives: true),
            Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await scope.Resolve<CircleDefinitionService>().GetCircleAsync(ChatApp.ChatCircle.Id), Is.Not.Null);
        Assert.That(await owner.Admin.IsAppRegistered(MomentsApp.AppId), Is.True);
    }

    /// <summary>
    /// Community isn't provisioned, but owns a drive and a circle: installing it again makes them, from its install, as
    /// neither can be made by hand while the app is uninstalled.
    /// </summary>
    [Test]
    public async Task AKnownUnprovisionedAppIsInstalledAgainWithItsDrive()
    {
        var owner = await LoginAsOwner();
        var app = KnownApps.Apps.Single(a => a.AppId == CommunityApp.AppId);
        var drive = app.Drives.Single();
        await owner.Admin.CreateDrive(drive.TargetDrive, drive.Name, allowAnonymousReads: false, appId: app.AppId,
            driveSlug: drive.DriveSlug, driveTypeSlug: drive.DriveTypeSlug);
        await owner.Admin.RegisterApp(app.AppId, new PermissionSetGrantRequest());
        Assert.That(await owner.Admin.Uninstall(app.AppId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));
        await RunPurgeAsync(owner);

        // Its circle grants nothing (it marks who came through Community's own flow), which an install may declare
        var onItsDrive = new DriveGrantRequest
        {
            PermissionedDrive = new PermissionedDrive { Drive = drive.TargetDrive, Permission = DrivePermission.ReadWrite }
        };
        var install = await owner.Admin.TryRegisterApp(app.AppId, new PermissionSetGrantRequest { Drives = [onItsDrive] },
            ownDrives: AppInstalls.OwnDrivesOf(app.AppId), circles: AppInstalls.CirclesOf(app.AppId));
        Assert.That(install.StatusCode, Is.EqualTo(HttpStatusCode.OK), install.Error?.Content);

        var (scope, ctx) = await MigrationContextAsync(owner);
        var registration = await scope.Resolve<IAppRegistrationService>().GetAppRegistration(app.AppId, ctx);
        Assert.That(registration!.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive), Does.Contain(drive.TargetDrive));
        Assert.That(await scope.Resolve<IDriveManager>().GetDriveAsync(drive.TargetDrive.Alias), Is.Not.Null,
            "its drive doesn't come back with its install");
        var circles = scope.Resolve<CircleDefinitionService>();
        var circle = await circles.GetCircleByAppSlugAsync(app.AppId, CommunityApp.CommunityCircle.Slug);
        Assert.That(circle, Is.Not.Null, "its circle doesn't come back with its install");

        // Granting nothing, as it was declared, it can still be changed: renamed, say
        circle!.Name = "Neighbours";
        await circles.UpdateAsync(circle);
        Assert.That((await circles.GetCircleAsync(circle.Id))?.Name, Is.EqualTo("Neighbours"));
    }

    [TestCase("community")]
    [TestCase("social-sync")]
    public async Task AKnownAppThatIsNotProvisionedIsUninstalledWithItsCircles(string slug)
    {
        var app = KnownApps.Apps.Single(a => a.AppSlug.ToString() == slug);
        var owner = await LoginAsOwner();
        await owner.Admin.RegisterApp(app.AppId, new PermissionSetGrantRequest());
        var (scope, _) = await MigrationContextAsync(owner);
        var definitions = scope.Resolve<CircleDefinitionService>();
        foreach (var circle in app.Circles)
        {
            await definitions.EnsureCircleExistsAsync(circle);
        }

        Assert.That(await owner.Admin.Uninstall(app.AppId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));

        Assert.That(await owner.Admin.IsAppRegistered(app.AppId), Is.False);
        foreach (var circle in app.Circles)
        {
            Assert.That(await definitions.GetCircleAsync(circle.Id), Is.Null, $"{circle.Name} outlived its app");
        }

        // Nothing is made for it until it is installed again, and then it is
        var orphan = await owner.Admin.TryCreateDrive(TargetDrive.NewTargetDrive(), "orphan", allowAnonymousReads: false,
            appId: app.AppId, driveSlug: new Odin.Core.OdinSlug("orphan"), driveTypeSlug: new Odin.Core.OdinSlug("orphan"));
        Assert.That(orphan.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a drive was made for the uninstalled app");
        await owner.Admin.RegisterApp(app.AppId, new PermissionSetGrantRequest());
        Assert.That(await owner.Admin.IsAppRegistered(app.AppId), Is.True);
    }

    /// <summary>
    /// A system drive goes only with its app's uninstall.  A declared circle may go by its own app, or by the owner when
    /// the app is an optional one; not by another app, nor by the owner when a system app depends on it.
    /// </summary>
    [Test]
    public async Task ASystemDriveIsRefusedOutsideAnUninstallAndADeclaredCircleToAllButItsAppAndTheOwner()
    {
        var owner = await LoginAsOwner();
        var deleteDrive = await owner.RefitFor<IRefitDriveManagement>().DeleteDrive(
            new TargetDriveRequest { TargetDrive = MomentsApp.MomentsDrive });
        Assert.That(deleteDrive.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var (scope, _) = await MigrationContextAsync(owner);
        var definitions = scope.Resolve<CircleDefinitionService>();
        Assert.DoesNotThrowAsync(() => definitions.AssertDeletableAsync(MomentsApp.MomentsCircle.Id), "the owner, an optional app's");
        Assert.DoesNotThrowAsync(() => definitions.AssertDeletableAsync(MomentsApp.MomentsCircle.Id, MomentsApp.AppId), "its own app");
        Assert.DoesNotThrowAsync(() => definitions.AssertDeletableAsync(ChatApp.ChatCircle.Id, ChatApp.AppId), "Chat, its own");

        Assert.ThrowsAsync<Odin.Core.Exceptions.OdinClientException>(() =>
            definitions.AssertDeletableAsync(MomentsApp.MomentsCircle.Id, LocationApp.AppId), "another app");
        Assert.ThrowsAsync<Odin.Core.Exceptions.OdinClientException>(() =>
            definitions.AssertDeletableAsync(ChatApp.ChatCircle.Id), "the owner, a system app's");
        Assert.ThrowsAsync<Odin.Core.Exceptions.OdinClientException>(() =>
            definitions.AssertDeletableAsync(ContactsApp.FriendsCircle.Id), "the owner, Friends");

        Assert.That(await scope.Resolve<IDriveManager>().GetDriveAsync(MomentsApp.MomentsDrive.Alias), Is.Not.Null);
        Assert.That(await definitions.GetCircleAsync(MomentsApp.MomentsCircle.Id), Is.Not.Null);
    }

    /// <summary>The owner deletes an optional app's declared circle from the owner console; a system app's stays.</summary>
    [Test]
    public async Task TheOwnerDeletesAnOptionalAppsDeclaredCircleNotASystemAppsOne()
    {
        var owner = await LoginAsOwner();
        var circles = owner.RefitFor<Odin.Hosting.Tests.OwnerApi.ApiClient.Membership.Circles.IRefitOwnerCircleDefinition>();
        Assert.That((await owner.Admin.GetCircleDefinition(MomentsApp.MomentsCircle.Id.Value)).OwnerMayDelete, Is.True,
            "the console isn't told it may offer delete");
        Assert.That((await owner.Admin.GetCircleDefinition(ChatApp.ChatCircle.Id.Value)).OwnerMayDelete, Is.False);

        var moments = await circles.DeleteCircleDefinition(MomentsApp.MomentsCircle.Id.Value);
        Assert.That(moments.IsSuccessStatusCode, Is.True, moments.Error?.Content);
        var (scope, _) = await MigrationContextAsync(owner);
        Assert.That(await scope.Resolve<CircleDefinitionService>().GetCircleAsync(MomentsApp.MomentsCircle.Id), Is.Null);

        var chat = await circles.DeleteCircleDefinition(ChatApp.ChatCircle.Id.Value);
        Assert.That(chat.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a system app's");
        Assert.That(TestUtils.ParseProblemDetails(chat.Error!), Is.EqualTo(Odin.Core.Exceptions.OdinClientErrorCode.CannotDeleteBuiltInCircle));
    }

    /// <summary>
    /// A declared circle the owner moved onto another app keeps its kind, and goes with that app only when it is an
    /// optional app's, which the owner may delete too.
    /// </summary>
    [Test]
    public async Task ADeclaredCircleMovedOntoAnotherAppKeepsItsKind()
    {
        var owner = await LoginAsOwner();
        var moments = await AppSession.ForRegisteredAppAsync(owner, MomentsApp.AppId);
        var api = moments.RefitFor<IConnectionNetworkHttpClientApiV2>();

        await owner.Admin.ReassignCircleOwningApp(ChatApp.ChatCircle.Id.Value, MomentsApp.AppId);
        var chats = await owner.Admin.GetCircleDefinition(ChatApp.ChatCircle.Id.Value);
        chats.GrantOn = CircleGrantOn.None;
        var change = await api.UpdateCircleDefinition(chats);
        Assert.That(change.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "changed the kind of Chat's circle");
        Assert.That(change.Error?.Content, Does.Contain("cannot change the kind"), "refused for another reason");
        Assert.That((await api.DeleteCircle(ChatApp.ChatCircle.Id.Value)).IsSuccessStatusCode, Is.False, "deleted Chat's circle");

        await owner.Admin.ReassignCircleOwningApp(WebDropApp.WebDropCircle.Id.Value, MomentsApp.AppId);
        var webDrop = await api.DeleteCircle(WebDropApp.WebDropCircle.Id.Value);
        Assert.That(webDrop.IsSuccessStatusCode, Is.True, webDrop.Error?.Content);
    }

    /// <summary>Uninstalling an app takes an optional app's declared circle the owner moved onto it.</summary>
    [Test]
    public async Task AnUninstallTakesAnOptionalAppsDeclaredCircleMovedOntoTheApp()
    {
        var owner = await LoginAsOwner();
        await owner.Admin.ReassignCircleOwningApp(WebDropApp.WebDropCircle.Id.Value, MomentsApp.AppId);

        Assert.That(await owner.Admin.Uninstall(MomentsApp.AppId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));
        await RunPurgeAsync(owner);

        var (scope, _) = await MigrationContextAsync(owner);
        Assert.That(await scope.Resolve<CircleDefinitionService>().GetCircleAsync(WebDropApp.WebDropCircle.Id), Is.Null);
    }

    /// <summary>An app changes the kind of the circle the platform declares for it, and deletes it, as any circle of its own.</summary>
    [Test]
    public async Task AnAppChangesAndDeletesItsOwnDeclaredCircle()
    {
        var owner = await LoginAsOwner();
        var circleId = MomentsApp.MomentsCircle.Id.Value;
        var moments = await AppSession.ForRegisteredAppAsync(owner, MomentsApp.AppId);
        var api = moments.RefitFor<IConnectionNetworkHttpClientApiV2>();

        var definition = await owner.Admin.GetCircleDefinition(circleId);
        Assert.That(definition.GrantOn, Is.EqualTo(CircleGrantOn.Review), "arrange");
        definition.GrantOn = CircleGrantOn.None;
        var update = await api.UpdateCircleDefinition(definition);
        Assert.That(update.IsSuccessStatusCode, Is.True, update.Error?.Content);
        Assert.That((await owner.Admin.GetCircleDefinition(circleId)).GrantOn, Is.EqualTo(CircleGrantOn.None));

        // And back: any kind its install could have declared
        definition.GrantOn = CircleGrantOn.Review;
        var back = await api.UpdateCircleDefinition(definition);
        Assert.That(back.IsSuccessStatusCode, Is.True, back.Error?.Content);

        var delete = await api.DeleteCircle(circleId);
        Assert.That(delete.IsSuccessStatusCode, Is.True, delete.Error?.Content);
        var (scope, _) = await MigrationContextAsync(owner);
        Assert.That(await scope.Resolve<CircleDefinitionService>().GetCircleAsync(circleId), Is.Null, "the circle is still there");
    }

    [Test]
    public async Task AConnectionLosesOnlyTheUninstalledAppsCircle()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);

        var review = await new V2ConnectionNetworkClient(frodo.Identity, frodo.Factory).MarkReviewedAsync(sam.Identity);
        Assert.That(review.IsSuccessStatusCode, Is.True, "arrange: review failed");
        var enrollment = (await frodo.Admin.GrantCircleToMany(MomentsApp.MomentsCircle.Id, [sam.Identity])).Content!;
        Assert.That(enrollment.Enrolled, Is.EqualTo(1), "arrange: Sam was not enrolled in Moments");

        var before = (await frodo.Connections.GetConnectionInfo(sam.Identity)).Content!.AccessGrant;
        var otherCircles = before.CircleGrants.Select(c => c.CircleId.Value)
            .Where(id => id != MomentsApp.MomentsCircle.Id.Value).ToList();
        Assert.That(otherCircles, Does.Contain(ChatApp.ChatCircle.Id.Value), "arrange: Sam is not in Chat");

        Assert.That(await frodo.Admin.Uninstall(MomentsApp.AppId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));

        var after = (await frodo.Connections.GetConnectionInfo(sam.Identity)).Content!.AccessGrant;
        Assert.That(after.CircleGrants.Select(c => c.CircleId.Value), Is.EquivalentTo(otherCircles),
            "Sam kept the Moments circle, or lost another");
        Assert.That(after.CircleGrants.SelectMany(c => c.DriveGrants).Any(g => g.PermissionedDrive.Drive == MomentsApp.MomentsDrive),
            Is.False, "Sam still holds a grant on the Moments drive");
    }

    /// <summary>The app's install as its definition says, with <paramref name="ownDrives"/> and its circles.</summary>
    private static Task<Refit.ApiResponse<RedactedAppRegistration>> InstallAsItsDefinitionSaysAsync(OwnerSession owner,
        Guid appId, List<CreateDriveRequest> ownDrives, string? askedSlug = null)
    {
        // A known app the tree doesn't register (Community) asks for nothing but its drives and circles
        var app = PlatformApps.Find(appId)!;
        var registration = app.Registration;
        return owner.Admin.TryRegisterApp(appId,
            new PermissionSetGrantRequest { PermissionSet = registration?.PermissionSet, Drives = registration?.Drives },
            circleMemberGrantRequest: registration?.CircleMemberPermissionGrant,
            appSlug: askedSlug == null ? app.AppSlug : new Odin.Core.OdinSlug(askedSlug),
            ownDrives: ownDrives, circles: AppInstalls.CirclesOf(appId));
    }

    /// <summary>
    /// Registers what a provisioned app has on an identity whose owner uses it: Email's, Vault's, Filesync's and Photos'
    /// drives are made by the owner's browser.
    /// </summary>
    private async Task InstallAsTheOwnerHasItAsync(OwnerSession owner, Guid appId)
    {
        if (PlatformApps.BrowserMadeDrives.Any(d => d.AppId == appId))
        {
            await GiveTheDrivesAnOlderIdentityHasAsync(owner, appId);
        }

        await owner.Admin.EnsureAppRegistered(appId);
    }

    private async Task AssertGoneAsync(OwnerSession owner, Guid appId, string when)
    {
        var (scope, ctx) = await MigrationContextAsync(owner);
        var driveManager = scope.Resolve<IDriveManager>();
        var drives = KnownDrives.Where(d => d.AppId == appId).Select(d => d.TargetDrive).ToList();
        foreach (var drive in drives)
        {
            Assert.That(await driveManager.GetDriveAsync(drive.Alias), Is.Null, $"its drive is there {when}");
        }

        var circles = await scope.Resolve<CircleDefinitionService>().GetCirclesAsync();
        Assert.That(circles.Where(c => c.AppId == appId), Is.Empty, $"its circle is there {when}");
        Assert.That(circles.SelectMany(c => c.DriveGrants ?? []).Any(g => drives.Contains(g.PermissionedDrive.Drive)), Is.False,
            $"a circle grants its drive {when}");

        foreach (var app in await scope.Resolve<IAppRegistrationService>().GetRegisteredAppsAsync(ctx))
        {
            var granted = (app.Grant?.DriveGrants ?? []).Select(g => g.PermissionedDrive.Drive)
                .Concat((app.CircleMemberPermissionSetGrantRequest?.Drives ?? []).Select(g => g.PermissionedDrive.Drive));
            Assert.That(granted.Any(drives.Contains), Is.False, $"{app.Name} grants its drive {when}");
        }
    }

    /// <summary>Winds the identity back to v0 and runs the version ladder to the release version.</summary>
    private async Task RunTheWholeLadderAsync(OwnerSession owner)
    {
        var (scope, _) = await MigrationContextAsync(owner);
        await scope.Resolve<TenantConfigService>().ForceVersionNumberAsync(0);
        await RunUpgradeAsync(owner);
    }
}
