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
        Assert.That(KnownApps.Apps.All(a => PlatformApps.IsPreinstalledOrKnown(a.AppId)), Is.True, "every app installed on demand is optional");

        Assert.That(PreinstalledAppIds.All(PreinstalledApps.Contains), Is.True);
        Assert.That(PreinstalledAppIds.All(Provisioner.IsProvisioned), Is.True);
        Assert.That(CoreAppIds.Any(PlatformApps.IsPreinstalledOrKnown), Is.False);
        Assert.That(CoreAppIds.All(AppUninstallService.IsCore), Is.True);
        Assert.That(PreinstalledAppIds.Any(AppUninstallService.IsCore), Is.False);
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

        var ownDrives = OwnDrivesOf(appId, zkMasterKey);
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
        Assert.That(circles, Is.EquivalentTo(CirclesOf(appId).Select(c => c.Slug.ToString())), "not the circles the install declared");

        // Chat is given back what its registration declares on the app's drives, which the uninstall took off it.
        var chatDeclared = ChatApp.Definition.Registration!;
        var chat = (await scope.Resolve<IAppRegistrationService>().GetAppRegistration(ChatApp.AppId, ctx))!;
        var returned = ownDrives.Select(d => d.TargetDrive).ToList();
        Assert.That(chat.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive),
            Is.SupersetOf(chatDeclared.Drives.Select(g => g.PermissionedDrive.Drive).Where(returned.Contains)),
            "Chat lost its grant on the app's drive");
        Assert.That(chat.CircleMemberPermissionSetGrantRequest.Drives.Select(g => g.PermissionedDrive.Drive),
            Is.SupersetOf(chatDeclared.CircleMemberPermissionGrant.Drives.Select(g => g.PermissionedDrive.Drive).Where(returned.Contains)),
            "Chat's circle members lost their grant on the app's drive");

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

        var refused = await InstallAsItsDefinitionSaysAsync(owner, appId, OwnDrivesOf(appId));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the drive is still being purged");
        Assert.That(refused.Error?.Content, Does.Contain("being removed in the background"));

        var (scope, ctx) = await MigrationContextAsync(owner);
        var provisioner = scope.Resolve<Provisioner>();
        await RunPurgeAsync(owner);
        await provisioner.EnsureAllAsync(ctx);
        Assert.That(await owner.Admin.IsAppRegistered(appId), Is.False, "the failed install left it to the provisioner");
        Assert.That(await scope.Resolve<IDriveManager>().GetDriveAsync(MomentsApp.MomentsDrive.Alias), Is.Null);

        var install = await InstallAsItsDefinitionSaysAsync(owner, appId, OwnDrivesOf(appId));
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
        var tooSoon = await InstallAsItsDefinitionSaysAsync(owner, VaultApp.AppId, OwnDrivesOf(VaultApp.AppId, zkMasterKey));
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

        await AssertInstalledAsItsRequestDefinesAsync(owner, zkMasterKey);
    }

    // Installs Vault with a drive named otherwise than the server's definition, and checks the request is what was made
    private async Task AssertInstalledAsItsRequestDefinesAsync(OwnerSession owner, byte[] zkMasterKey)
    {
        var ownDrives = OwnDrivesOf(VaultApp.AppId, zkMasterKey);
        ownDrives.Single().Name = "My vault";
        var install = await InstallAsItsDefinitionSaysAsync(owner, VaultApp.AppId, ownDrives);
        Assert.That(install.StatusCode, Is.EqualTo(HttpStatusCode.OK), install.Error?.Content);

        var (scope, ctx) = await MigrationContextAsync(owner);
        var drive = await scope.Resolve<IDriveManager>().GetDriveAsync(VaultApp.VaultDrive.Alias);
        Assert.That((drive?.Name, drive?.SharingModel, drive?.OwnerOnly),
            Is.EqualTo(("My vault", ownDrives.Single().SharingModel, ownDrives.Single().OwnerOnly)), "not the drive the install asked for");

        var registration = await scope.Resolve<IAppRegistrationService>().GetAppRegistration(VaultApp.AppId, ctx);
        Assert.That(registration!.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive), Does.Contain(VaultApp.VaultDrive),
            "the Vault app wasn't granted its drive");

        var circles = scope.Resolve<CircleDefinitionService>();
        var circle = await circles.GetCircleByAppSlugAsync(VaultApp.AppId, VaultApp.VaultCircle.Slug);
        Assert.That(circle?.Id.Value, Is.Not.Null.And.Not.EqualTo(VaultApp.VaultCircle.Id.Value),
            "the circle is missing, or was made from the server's definition");
        Assert.That((await scope.Resolve<Provisioner>().GetMissingZeroKnowledgeDrivesAsync()).Select(d => d.AppId),
            Does.Not.Contain(VaultApp.AppId), "the owner's browser is asked for the Vault drive");
    }

    /// <summary>
    /// Installed again, an app has what its install asked for, under the tree's address; Chat, revoked meanwhile, gets its
    /// grant on the returning drive back and stays revoked.
    /// </summary>
    [Test]
    public async Task AReinstallKeepsWhatTheInstallAskedForAtTheTreesAddressAndARevokedChatStaysRevoked()
    {
        var owner = await LoginAsOwner();
        var appId = MomentsApp.AppId;
        Assert.That(await owner.Admin.Uninstall(appId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));
        await RunPurgeAsync(owner);
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();
        await registrations.MarkRevokedAsync(ChatApp.AppId);

        await owner.Admin.RegisterApp(appId, new PermissionSetGrantRequest(), appSlug: new Odin.Core.OdinSlug("my-moments"),
            ownDrives: OwnDrivesOf(appId));

        var moments = (await registrations.GetAppRegistration(appId, ctx))!;
        Assert.That(moments.AppSlug.ToString(), Is.EqualTo("moments"), "not at the tree's address");
        Assert.That(moments.Grant.DriveGrants, Is.Empty, "given grants its install didn't ask for");

        var chat = (await registrations.GetAppRegistration(ChatApp.AppId, ctx))!;
        Assert.That(chat.IsRevoked, Is.True, "restoring Chat's grant lifted its revocation");
        Assert.That(chat.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive), Does.Contain(MomentsApp.MomentsDrive));
        Assert.That(chat.CircleMemberPermissionSetGrantRequest.Drives.Select(g => g.PermissionedDrive.Drive),
            Does.Not.Contain(MomentsApp.MomentsDrive), "a revoked Chat's members were handed a grant");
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
    /// Community isn't provisioned, but owns a drive: installing it again makes it, from its install, as it can't be made
    /// by hand while the app is uninstalled.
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

        // Not its circle, which grants nothing and so can't be declared by an install (as at its first install)
        var onItsDrive = new DriveGrantRequest
        {
            PermissionedDrive = new PermissionedDrive { Drive = drive.TargetDrive, Permission = DrivePermission.ReadWrite }
        };
        var install = await owner.Admin.TryRegisterApp(app.AppId, new PermissionSetGrantRequest { Drives = [onItsDrive] },
            ownDrives: OwnDrivesOf(app.AppId));
        Assert.That(install.StatusCode, Is.EqualTo(HttpStatusCode.OK), install.Error?.Content);

        var (scope, ctx) = await MigrationContextAsync(owner);
        var registration = await scope.Resolve<IAppRegistrationService>().GetAppRegistration(app.AppId, ctx);
        Assert.That(registration!.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive), Does.Contain(drive.TargetDrive));
        Assert.That(await scope.Resolve<IDriveManager>().GetDriveAsync(drive.TargetDrive.Alias), Is.Not.Null,
            "its drive doesn't come back with its install");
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

    [Test]
    public async Task ASystemDriveOrBuiltInCircleIsStillRefusedOutsideAnUninstall()
    {
        var owner = await LoginAsOwner();
        var deleteDrive = await owner.RefitFor<IRefitDriveManagement>().DeleteDrive(
            new TargetDriveRequest { TargetDrive = MomentsApp.MomentsDrive });
        Assert.That(deleteDrive.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var (scope, _) = await MigrationContextAsync(owner);
        var definitions = scope.Resolve<CircleDefinitionService>();
        Assert.ThrowsAsync<Odin.Core.Exceptions.OdinClientException>(() =>
            definitions.AssertDeletableAsync(MomentsApp.MomentsCircle.Id));

        // Nor does naming an app that doesn't own the circle, or a core app, let one through.
        Assert.ThrowsAsync<Odin.Core.Exceptions.OdinClientException>(() =>
            definitions.AssertDeletableAsync(MomentsApp.MomentsCircle.Id, LocationApp.AppId));
        Assert.ThrowsAsync<Odin.Core.Exceptions.OdinClientException>(() =>
            definitions.AssertDeletableAsync(ChatApp.ChatCircle.Id, ChatApp.AppId));

        Assert.That(await scope.Resolve<IDriveManager>().GetDriveAsync(MomentsApp.MomentsDrive.Alias), Is.Not.Null);
        Assert.That(await definitions.GetCircleAsync(MomentsApp.MomentsCircle.Id), Is.Not.Null);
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

    /// <summary>
    /// What an app's install sends for the drives it owns: its definition of each (here the tree's, as the app ships it),
    /// a private one with its keys made in the owner's browser.
    /// </summary>
    private static List<CreateDriveRequest> OwnDrivesOf(Guid appId, byte[]? zkMasterKey = null) =>
        KnownDrives.Where(d => d.AppId == appId).Select(d => new CreateDriveRequest
        {
            Name = d.Name, TargetDrive = d.TargetDrive, Metadata = d.Metadata, AppId = d.AppId,
            DriveSlug = d.DriveSlug, DriveTypeSlug = d.DriveTypeSlug, AllowAnonymousReads = d.AllowAnonymousReads,
            AllowSubscriptions = d.AllowSubscriptions, AllowCdn = d.AllowCdn, RequirePayloadHashes = d.RequirePayloadHashes,
            BlockEnumeration = d.BlockEnumeration, OwnerOnly = d.OwnerOnly, Attributes = d.Attributes, SharingModel = d.SharingModel,
            ZkKeys = d.SharingModel.IsZeroKnowledgeDrive() ? ZkBrowser.MakeDriveKeys(d.TargetDrive.Alias, zkMasterKey!).Request : null
        }).ToList();

    /// <summary>The circles an app's install declares: as its definition has them, with no id, which the server gives.</summary>
    private static List<CreateAppCircleRequest> CirclesOf(Guid appId) =>
        PlatformApps.AllCircles.Where(c => c.AppId == appId).Select(c => new CreateAppCircleRequest
        {
            Name = c.Name, Slug = c.Slug, Description = c.Description, Emoji = c.Emoji, DriveGrants = c.DriveGrants,
            Permissions = c.Permissions, Designation = c.Designation, GrantOn = c.GrantOn
        }).ToList();

    /// <summary>The app's install as its definition says, with <paramref name="ownDrives"/> and its circles.</summary>
    private static Task<Refit.ApiResponse<RedactedAppRegistration>> InstallAsItsDefinitionSaysAsync(OwnerSession owner,
        Guid appId, List<CreateDriveRequest> ownDrives)
    {
        // A known app the tree doesn't register (Community) asks for nothing but its drives and circles
        var app = PlatformApps.Find(appId)!;
        var registration = app.Registration;
        return owner.Admin.TryRegisterApp(appId,
            new PermissionSetGrantRequest { PermissionSet = registration?.PermissionSet, Drives = registration?.Drives },
            circleMemberGrantRequest: registration?.CircleMemberPermissionGrant, appSlug: app.AppSlug,
            ownDrives: ownDrives, circles: CirclesOf(appId));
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
