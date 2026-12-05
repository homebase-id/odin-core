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
using Odin.Services.Apps.Builtin;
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
        SystemAppConstants.EmailAppId,
        SystemAppConstants.LocationAppId,
        SystemAppConstants.MomentsAppId,
        SystemAppConstants.WebdropAppId,
        SystemAppConstants.VaultAppId,
        SystemAppConstants.ListsAppId,
        SystemAppConstants.MailAppId,
        SystemAppConstants.FilesyncAppId,
        SystemAppConstants.PhotobaseAppId,
    ];

    private static readonly Guid[] CoreAppIds =
    [
        SystemAppConstants.ChatAppId,
        SystemAppConstants.ContactsAppId,
        SystemAppConstants.FeedAppId,
        SystemAppConstants.HomePageAppId,
        SystemAppConstants.RecoveryAppId,
        SystemAppConstants.SystemAppId,
    ];

    /// <summary>Every drive a known app owns, the carry-overs without a tree entry (Lists, Mail) included.</summary>
    private static readonly CreateDriveRequest[] KnownDrives =
        [..BuiltinApps.AllDrives, BuiltinDrives.ListsDrive, BuiltinDrives.MailDrive];

    /// <summary>
    /// A new app has to be put on one list or the other here, so whether the owner may remove it is decided, not
    /// defaulted.
    /// </summary>
    [Test]
    public void EveryProvisionedAppIsEitherCoreOrPreinstalled()
    {
        Assert.That(CoreApps.Apps.Select(a => a.AppId), Is.EquivalentTo(CoreAppIds));
        Assert.That(PreinstalledApps.Apps.Select(a => a.AppId),
            Is.EquivalentTo(PreinstalledAppIds.Except([SystemAppConstants.ListsAppId, SystemAppConstants.MailAppId])));
        Assert.That(BuiltinApps.Provisioned.Select(a => a.AppId), Is.EquivalentTo(CoreAppIds.Concat(PreinstalledAppIds)
            .Except([SystemAppConstants.ListsAppId, SystemAppConstants.MailAppId])));
        Assert.That(KnownApps.Apps.All(a => BuiltinApps.IsPreinstalledOrKnown(a.AppId)), Is.True, "every app installed on demand is optional");

        Assert.That(PreinstalledAppIds.All(PreinstalledApps.Contains), Is.True);
        Assert.That(PreinstalledAppIds.All(BuiltinProvisioner.IsProvisioned), Is.True);
        Assert.That(CoreAppIds.Any(BuiltinApps.IsPreinstalledOrKnown), Is.False);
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

        var (scope, ctx) = await MigrationContextAsync(owner);
        Assert.That((await scope.Resolve<IAppRegistrationService>().GetAppRegistration(appId, ctx))!.IsRevoked, Is.False);
    }

    [Test]
    public async Task AnAppThatIsNotCoreCanStillBeRevokedAndRestored()
    {
        var owner = await LoginAsOwner();
        var appId = SystemAppConstants.MomentsAppId;
        await InstallAsTheOwnerHasItAsync(owner, appId);
        var byId = new GetAppRequest { AppId = appId };
        var v1 = owner.RefitFor<IRefitOwnerAppRegistration>();
        var v2 = owner.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<IAppRegistrationService>();

        Assert.That((await v1.RevokeApp(byId)).IsSuccessStatusCode, Is.True, "V1 revoke");
        Assert.That((await registrations.GetAppRegistration(appId, ctx))!.IsRevoked, Is.True, "V1 revoke");
        Assert.That((await v1.RemoveAppRevocation(byId)).IsSuccessStatusCode, Is.True, "V1 allow");

        Assert.That((await v2.RevokeApp(byId)).IsSuccessStatusCode, Is.True, "V2 revoke");
        Assert.That((await registrations.GetAppRegistration(appId, ctx))!.IsRevoked, Is.True, "V2 revoke");
        Assert.That((await v2.AllowApp(byId)).IsSuccessStatusCode, Is.True, "V2 allow");
        Assert.That((await registrations.GetAppRegistration(appId, ctx))!.IsRevoked, Is.False);
    }

    /// <summary>A core app revoked before revoking one was refused can be restored, on either route.</summary>
    [Test]
    public async Task ACoreAppRevokedEarlierCanStillBeRestored()
    {
        var owner = await LoginAsOwner();
        var appId = SystemAppConstants.ChatAppId;
        var byId = new GetAppRequest { AppId = appId };
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();

        await registrations.MarkRevokedAsync(appId);
        Assert.That((await owner.RefitFor<IRefitOwnerAppRegistration>().RemoveAppRevocation(byId)).IsSuccessStatusCode,
            Is.True, "V1 allow");
        Assert.That((await registrations.GetAppRegistration(appId, ctx))!.IsRevoked, Is.False, "V1 allow");

        await registrations.MarkRevokedAsync(appId);
        Assert.That((await owner.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>().AllowApp(byId)).IsSuccessStatusCode,
            Is.True, "V2 allow");
        Assert.That((await registrations.GetAppRegistration(appId, ctx))!.IsRevoked, Is.False, "V2 allow");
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
        await scope.Resolve<BuiltinProvisioner>().EnsureAllAsync(ctx);

        Assert.That(await owner.Admin.IsAppRegistered(appId), Is.False, "the upgrade registered it again");
        await AssertGoneAsync(owner, appId, "after the upgrade");
        Assert.That((await scope.Resolve<BuiltinProvisioner>().GetMissingZeroKnowledgeDrivesAsync()).Any(d => d.AppId == appId),
            Is.False, "the owner's browser is asked to create its drive");
    }

    [TestCaseSource(nameof(PreinstalledAppIds))]
    public async Task RegisteringAnUninstalledAppAgainBringsItBackAsOnANewIdentity(Guid appId)
    {
        var owner = await LoginAsOwner();
        await InstallAsTheOwnerHasItAsync(owner, appId);
        Assert.That(await owner.Admin.Uninstall(appId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));
        await RunPurgeAsync(owner);

        // Granted its own server-made drives, as its install asks: they have to be back before the grant is made.
        var serverMade = KnownDrives.Where(d => d.AppId == appId && !d.SharingModel.IsZeroKnowledgeDrive()).ToList();
        await owner.Admin.RegisterApp(appId, new PermissionSetGrantRequest
        {
            Drives = serverMade.Select(d => new DriveGrantRequest
            {
                PermissionedDrive = new PermissionedDrive { Drive = d.TargetDrive, Permission = DrivePermission.ReadWrite }
            }).ToList()
        });

        var (scope, ctx) = await MigrationContextAsync(owner);
        var driveManager = scope.Resolve<IDriveManager>();
        foreach (var drive in serverMade)
        {
            Assert.That(await driveManager.GetDriveAsync(drive.TargetDrive.Alias), Is.Not.Null, $"{drive.Name} is not back");
        }

        var browserMade = BuiltinApps.BrowserMadeDrives.Where(d => d.AppId == appId).Select(d => d.TargetDrive).ToList();
        var missing = (await scope.Resolve<BuiltinProvisioner>().GetMissingZeroKnowledgeDrivesAsync()).Select(d => d.TargetDrive);
        Assert.That(missing, Is.SupersetOf(browserMade), "the owner's browser isn't asked to create its drive again");

        // Its circles come with its drives, or once the browser has made them.
        var circles = (await scope.Resolve<CircleDefinitionService>().GetCirclesAsync()).Select(c => c.Id.Value).ToList();
        var expected = BuiltinApps.SeededCircles.Where(c => c.AppId == appId).Select(c => c.Id.Value).ToList();
        if (browserMade.Count == 0)
        {
            Assert.That(circles, Is.SupersetOf(expected), "its circles are not back");
        }
        else
        {
            Assert.That(circles, Has.None.Matches<Guid>(expected.Contains), "its circles came before its drive");
        }

        // Chat is given back what its registration declares on the app's drives, which the uninstall took off it.
        var chatDeclared = SystemAppConstants.ChatAppRegistrationRequest;
        var chat = (await scope.Resolve<IAppRegistrationService>().GetAppRegistration(SystemAppConstants.ChatAppId, ctx))!;
        var returned = serverMade.Select(d => d.TargetDrive).ToList();
        Assert.That(chat.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive),
            Is.SupersetOf(chatDeclared.Drives.Select(g => g.PermissionedDrive.Drive).Where(returned.Contains)),
            "Chat lost its grant on the app's drive");
        Assert.That(chat.CircleMemberPermissionSetGrantRequest.Drives.Select(g => g.PermissionedDrive.Drive),
            Is.SupersetOf(chatDeclared.CircleMemberPermissionGrant.Drives.Select(g => g.PermissionedDrive.Drive).Where(returned.Contains)),
            "Chat's circle members lost their grant on the app's drive");

        await scope.Resolve<BuiltinProvisioner>().EnsureAllAsync(ctx);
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
        var appId = SystemAppConstants.MomentsAppId;
        Assert.That(await owner.Admin.Uninstall(appId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));

        var refused = await owner.Admin.TryRegisterApp(appId, new PermissionSetGrantRequest());
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the drive is still being purged");
        Assert.That(refused.Error?.Content, Does.Contain("being removed in the background"));

        var (scope, ctx) = await MigrationContextAsync(owner);
        var provisioner = scope.Resolve<BuiltinProvisioner>();
        await RunPurgeAsync(owner);
        await provisioner.EnsureAllAsync(ctx);
        Assert.That(await owner.Admin.IsAppRegistered(appId), Is.False, "the failed install left it to the provisioner");
        Assert.That(await scope.Resolve<IDriveManager>().GetDriveAsync(WellKnownAppDrives.MomentsDrive.Alias), Is.Null);

        await owner.Admin.RegisterApp(appId, new PermissionSetGrantRequest());
        Assert.That(await scope.Resolve<IDriveManager>().GetDriveAsync(WellKnownAppDrives.MomentsDrive.Alias), Is.Not.Null);
    }

    /// <summary>
    /// A browser-made drive (Vault) of an uninstalled app can't be created, so no system drive is left without its app;
    /// once the app is installed again, the owner's browser is asked for it, and its circle follows.
    /// </summary>
    [Test]
    public async Task AnUninstalledAppsBrowserMadeDriveWaitsForTheAppToBeInstalledAgain()
    {
        var (owner, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await ZkOwnerSteps.CreateMissingDrivesAsync(owner, zkMasterKey);
        Assert.That(await owner.Admin.Uninstall(SystemAppConstants.VaultAppId, deleteOwnedCirclesAndDrives: true),
            Is.EqualTo(HttpStatusCode.OK));

        // Its drive is still being purged, which the browser couldn't make again, so the install waits for that
        var tooSoon = await owner.Admin.TryRegisterApp(SystemAppConstants.VaultAppId, new PermissionSetGrantRequest());
        Assert.That(tooSoon.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "installed while its drive is purged");
        await RunPurgeAsync(owner);

        var vault = BuiltinApps.BrowserMadeDrives.Single(d => d.AppId == SystemAppConstants.VaultAppId);
        var keys = ZkBrowser.MakeDriveKeys(vault.TargetDrive.Alias, zkMasterKey);
        var refused = await owner.Admin.TryCreateDrive(vault.TargetDrive, vault.Name, allowAnonymousReads: false,
            appId: vault.AppId, driveSlug: vault.DriveSlug, driveTypeSlug: vault.DriveTypeSlug, sharingModel: vault.SharingModel,
            zkKeys: keys.Request);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a Vault drive was made without its app");

        // Asking, as its own install might, for its drive, which the browser hasn't made again yet, for itself and its
        // circles' members
        var onVault = new DriveGrantRequest
        {
            PermissionedDrive = new PermissionedDrive { Drive = vault.TargetDrive, Permission = DrivePermission.ReadWrite }
        };
        await owner.Admin.RegisterApp(SystemAppConstants.VaultAppId, new PermissionSetGrantRequest { Drives = [onVault] },
            circleMemberGrantRequest: new PermissionSetGrantRequest { Drives = [onVault] });
        var created = await ZkOwnerSteps.CreateMissingDrivesAsync(owner, zkMasterKey);
        Assert.That(created.Keys, Does.Contain(vault.TargetDrive.Alias.Value), "the browser was not asked for the Vault drive");

        var (scope, ctx) = await MigrationContextAsync(owner);
        Assert.That(await scope.Resolve<CircleDefinitionService>().GetCircleAsync(BuiltinCircles.VaultCircle.Id), Is.Not.Null,
            "the Vault circle didn't follow its drive");
        var registration = await scope.Resolve<IAppRegistrationService>().GetAppRegistration(SystemAppConstants.VaultAppId, ctx);
        Assert.That(registration!.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive), Does.Contain(vault.TargetDrive),
            "the Vault app wasn't granted its drive once it was made");
    }

    /// <summary>
    /// Installed again, an app has what its install asked for, under the tree's address; Chat, revoked meanwhile, gets its
    /// grant on the returning drive back and stays revoked.
    /// </summary>
    [Test]
    public async Task AReinstallKeepsWhatTheInstallAskedForAtTheTreesAddressAndARevokedChatStaysRevoked()
    {
        var owner = await LoginAsOwner();
        var appId = SystemAppConstants.MomentsAppId;
        Assert.That(await owner.Admin.Uninstall(appId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));
        await RunPurgeAsync(owner);
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();
        await registrations.MarkRevokedAsync(SystemAppConstants.ChatAppId);

        await owner.Admin.RegisterApp(appId, new PermissionSetGrantRequest(), appSlug: new Odin.Core.OdinSlug("my-moments"));

        var moments = (await registrations.GetAppRegistration(appId, ctx))!;
        Assert.That(moments.AppSlug.ToString(), Is.EqualTo("moments"), "not at the tree's address");
        Assert.That(moments.Grant.DriveGrants, Is.Empty, "given grants its install didn't ask for");

        var chat = (await registrations.GetAppRegistration(SystemAppConstants.ChatAppId, ctx))!;
        Assert.That(chat.IsRevoked, Is.True, "restoring Chat's grant lifted its revocation");
        Assert.That(chat.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive), Does.Contain(WellKnownAppDrives.MomentsDrive));
        Assert.That(chat.CircleMemberPermissionSetGrantRequest.Drives.Select(g => g.PermissionedDrive.Drive),
            Does.Not.Contain(WellKnownAppDrives.MomentsDrive), "a revoked Chat's members were handed a grant");
    }

    [Test]
    public async Task AnUninstalledAppsCircleCanNotBeCreated()
    {
        var owner = await LoginAsOwner();
        Assert.That(await owner.Admin.Uninstall(SystemAppConstants.MomentsAppId, deleteOwnedCirclesAndDrives: true),
            Is.EqualTo(HttpStatusCode.OK));

        var (scope, _) = await MigrationContextAsync(owner);
        var refused = Assert.ThrowsAsync<Odin.Core.Exceptions.OdinClientException>(() =>
            scope.Resolve<CircleDefinitionService>().CreateAsync(new CreateCircleRequest
            {
                Id = Guid.NewGuid(), Name = "after Moments", Slug = new Odin.Core.OdinSlug("after-moments"),
                AppId = SystemAppConstants.MomentsAppId, DriveGrants = [],
                Permissions = new Odin.Services.Authorization.Permissions.PermissionSet(Odin.Services.Authorization.Permissions.PermissionKeys.ReadCircleMembership)
            }));
        Assert.That(refused!.ErrorCode, Is.EqualTo(Odin.Core.Exceptions.OdinClientErrorCode.OwningAppUninstalled));
    }

    [Test]
    public async Task AnUninstalledAppsServerMadeDriveCanNotBeCreatedByHand()
    {
        var owner = await LoginAsOwner();
        Assert.That(await owner.Admin.Uninstall(SystemAppConstants.MomentsAppId, deleteOwnedCirclesAndDrives: true),
            Is.EqualTo(HttpStatusCode.OK));
        await RunPurgeAsync(owner);

        var moments = BuiltinDrives.MomentsDrive;
        var refused = await owner.Admin.TryCreateDrive(moments.TargetDrive, moments.Name, allowAnonymousReads: false,
            appId: moments.AppId, driveSlug: moments.DriveSlug, driveTypeSlug: moments.DriveTypeSlug);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a Moments drive was made without its app");

        var another = await owner.Admin.TryCreateDrive(TargetDrive.NewTargetDrive(), "another", allowAnonymousReads: false,
            appId: SystemAppConstants.MomentsAppId, driveSlug: new Odin.Core.OdinSlug("another"),
            driveTypeSlug: new Odin.Core.OdinSlug("another"));
        Assert.That(another.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a drive was made for the uninstalled app");
    }

    /// <summary>A core circle the owner moved onto an optional app doesn't go with it: the tree says whose it is.</summary>
    [Test]
    public async Task ACoreCircleMovedOntoAnOptionalAppIsNotDeletedWithIt()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        await scope.Resolve<CircleNetworkService>().ReassignCircleOwningAppAsync(BuiltinCircles.ChatCircle.Id,
            SystemAppConstants.MomentsAppId, ctx);

        Assert.That(await owner.Admin.Uninstall(SystemAppConstants.MomentsAppId, deleteOwnedCirclesAndDrives: true),
            Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await scope.Resolve<CircleDefinitionService>().GetCircleAsync(BuiltinCircles.ChatCircle.Id), Is.Not.Null);
        Assert.That(await owner.Admin.IsAppRegistered(SystemAppConstants.MomentsAppId), Is.True);
    }

    /// <summary>
    /// Community isn't provisioned, but owns a drive and a circle: installing it again makes them, as neither can be made
    /// by hand while it is uninstalled, so the install can be granted them.
    /// </summary>
    [Test]
    public async Task AKnownUnprovisionedAppIsInstalledAgainWithItsDrive()
    {
        var owner = await LoginAsOwner();
        var app = KnownApps.Apps.Single(a => a.AppId == SystemAppConstants.CommunityAppId);
        var drive = app.Drives.Single();
        await owner.Admin.CreateDrive(drive.TargetDrive, drive.Name, allowAnonymousReads: false, appId: app.AppId,
            driveSlug: drive.DriveSlug, driveTypeSlug: drive.DriveTypeSlug);
        await owner.Admin.RegisterApp(app.AppId, new PermissionSetGrantRequest());
        Assert.That(await owner.Admin.Uninstall(app.AppId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));
        await RunPurgeAsync(owner);

        var onItsDrive = new DriveGrantRequest
        {
            PermissionedDrive = new PermissionedDrive { Drive = drive.TargetDrive, Permission = DrivePermission.ReadWrite }
        };
        await owner.Admin.RegisterApp(app.AppId, new PermissionSetGrantRequest { Drives = [onItsDrive] });

        var (scope, ctx) = await MigrationContextAsync(owner);
        var registration = await scope.Resolve<IAppRegistrationService>().GetAppRegistration(app.AppId, ctx);
        Assert.That(registration!.Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive), Does.Contain(drive.TargetDrive));
        Assert.That(await scope.Resolve<CircleDefinitionService>().GetCircleAsync(BuiltinCircles.CommunityCircle.Id), Is.Not.Null,
            "its circle comes back with its drive");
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
            new TargetDriveRequest { TargetDrive = WellKnownAppDrives.MomentsDrive });
        Assert.That(deleteDrive.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var (scope, _) = await MigrationContextAsync(owner);
        var definitions = scope.Resolve<CircleDefinitionService>();
        Assert.ThrowsAsync<Odin.Core.Exceptions.OdinClientException>(() =>
            definitions.AssertDeletableAsync(BuiltinCircles.MomentsCircle.Id));

        // Nor does naming an app that doesn't own the circle, or a core app, let one through.
        Assert.ThrowsAsync<Odin.Core.Exceptions.OdinClientException>(() =>
            definitions.AssertDeletableAsync(BuiltinCircles.MomentsCircle.Id, SystemAppConstants.LocationAppId));
        Assert.ThrowsAsync<Odin.Core.Exceptions.OdinClientException>(() =>
            definitions.AssertDeletableAsync(BuiltinCircles.ChatCircle.Id, SystemAppConstants.ChatAppId));

        Assert.That(await scope.Resolve<IDriveManager>().GetDriveAsync(WellKnownAppDrives.MomentsDrive.Alias), Is.Not.Null);
        Assert.That(await definitions.GetCircleAsync(BuiltinCircles.MomentsCircle.Id), Is.Not.Null);
    }

    [Test]
    public async Task AConnectionLosesOnlyTheUninstalledAppsCircle()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);

        var review = await new V2ConnectionNetworkClient(frodo.Identity, frodo.Factory).MarkReviewedAsync(sam.Identity);
        Assert.That(review.IsSuccessStatusCode, Is.True, "arrange: review failed");
        var enrollment = (await frodo.Admin.GrantCircleToMany(BuiltinCircles.MomentsCircle.Id, [sam.Identity])).Content!;
        Assert.That(enrollment.Enrolled, Is.EqualTo(1), "arrange: Sam was not enrolled in Moments");

        var before = (await frodo.Connections.GetConnectionInfo(sam.Identity)).Content!.AccessGrant;
        var otherCircles = before.CircleGrants.Select(c => c.CircleId.Value)
            .Where(id => id != BuiltinCircles.MomentsCircle.Id.Value).ToList();
        Assert.That(otherCircles, Does.Contain(BuiltinCircles.ChatCircle.Id.Value), "arrange: Sam is not in Chat");

        Assert.That(await frodo.Admin.Uninstall(SystemAppConstants.MomentsAppId, deleteOwnedCirclesAndDrives: true), Is.EqualTo(HttpStatusCode.OK));

        var after = (await frodo.Connections.GetConnectionInfo(sam.Identity)).Content!.AccessGrant;
        Assert.That(after.CircleGrants.Select(c => c.CircleId.Value), Is.EquivalentTo(otherCircles),
            "Sam kept the Moments circle, or lost another");
        Assert.That(after.CircleGrants.SelectMany(c => c.DriveGrants).Any(g => g.PermissionedDrive.Drive == WellKnownAppDrives.MomentsDrive),
            Is.False, "Sam still holds a grant on the Moments drive");
    }

    /// <summary>
    /// Registers what a provisioned app has on an identity whose owner uses it: Lists and Mail are registered by
    /// their own install, and Email's, Vault's, Filesync's and Photos' drives are made by the owner's browser.
    /// </summary>
    private async Task InstallAsTheOwnerHasItAsync(OwnerSession owner, Guid appId)
    {
        if (BuiltinApps.BrowserMadeDrives.Any(d => d.AppId == appId))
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
