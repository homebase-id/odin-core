#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;

namespace Odin.Hosting.Tests.V2.AppDrives;

/// <summary>
/// <c>app-drive-management/restore-grants</c>: a pre-installed or core app widens its own grants on the drives it owns to
/// what its definition declares, on its own token, and is told what only the owner can grant.
/// </summary>
[TestFixture]
public class RestoreGrantsTests : V2Fixture
{
    private static readonly DrivePermission Declared =
        FeedApp.Definition.Grants.Single(g => g.Drive == FeedApp.FeedDrive).Permission;

    [Test]
    public async Task Feed_WidensItsGrantOnItsOwnDrive_KeepingTheKey_AndOnceIsEnough()
    {
        var owner = await LoginAsOwner();

        // As an older identity's Feed holds it: Read and Write, not the ReadWrite it declares
        await SetGrantAsync(owner, FeedApp.AppId, FeedApp.FeedDrive, DrivePermission.Read | DrivePermission.Write);
        var feed = await AppSession.ForRegisteredAppAsync(owner, FeedApp.AppId);

        var restore = await feed.RefitFor<IRefitAppDriveManagement>().RestoreGrants();
        Assert.That(restore.StatusCode, Is.EqualTo(HttpStatusCode.OK), restore.Error?.Content);
        Assert.That(restore.Content!.Widened.Select(d => (d.Drive, d.Permission)), Does.Contain((FeedApp.FeedDrive, Declared)));
        Assert.That(restore.Content.NeedTheOwner, Is.Empty);

        var grant = (await owner.Admin.GetRegisteredApp(FeedApp.AppId)).Grant.DriveGrants
            .Single(g => g.PermissionedDrive.Drive == FeedApp.FeedDrive);
        Assert.That((grant.PermissionedDrive.Permission, grant.HasStorageKey), Is.EqualTo((Declared, true)),
            "widened, with the key the grant had");

        var again = await feed.RefitFor<IRefitAppDriveManagement>().RestoreGrants();
        Assert.That(again.Content!.Widened, Is.Empty, "nothing left to widen");
    }

    [Test]
    public async Task Feed_DoesntTouchAnotherAppsDrive()
    {
        var owner = await LoginAsOwner();

        // Feed declares Read on the Contacts app's Contact drive
        await SetGrantAsync(owner, FeedApp.AppId, ContactsApp.ContactDrive, null);
        var feed = await AppSession.ForRegisteredAppAsync(owner, FeedApp.AppId);

        var restore = await feed.RefitFor<IRefitAppDriveManagement>().RestoreGrants();
        Assert.That(restore.StatusCode, Is.EqualTo(HttpStatusCode.OK), restore.Error?.Content);
        Assert.That(restore.Content!.Widened.Concat(restore.Content.NeedTheOwner).Select(d => d.Drive),
            Does.Not.Contain(ContactsApp.ContactDrive));
        Assert.That((await owner.Admin.GetRegisteredApp(FeedApp.AppId)).Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive),
            Does.Not.Contain(ContactsApp.ContactDrive), "the app granted itself another app's drive");
    }

    [Test]
    public async Task AReadItHoldsNoKeyFor_IsLeftForTheOwner()
    {
        var owner = await LoginAsOwner();

        // Write alone carries no key: Read needs one, which the app's token can't open
        await SetGrantAsync(owner, FeedApp.AppId, FeedApp.FeedDrive, DrivePermission.Write);
        var feed = await AppSession.ForRegisteredAppAsync(owner, FeedApp.AppId);

        var restore = await feed.RefitFor<IRefitAppDriveManagement>().RestoreGrants();
        Assert.That(restore.StatusCode, Is.EqualTo(HttpStatusCode.OK), restore.Error?.Content);
        Assert.That(restore.Content!.NeedTheOwner.Select(d => (d.Drive, d.Permission)),
            Does.Contain((FeedApp.FeedDrive, DrivePermission.Write | Declared)));
        Assert.That(restore.Content.Widened.Select(d => d.Drive), Does.Not.Contain(FeedApp.FeedDrive));
        Assert.That((await owner.Admin.GetRegisteredApp(FeedApp.AppId)).Grant.DriveGrants
                .Single(g => g.PermissionedDrive.Drive == FeedApp.FeedDrive).PermissionedDrive.Permission,
            Is.EqualTo(DrivePermission.Write), "the grant was changed");
    }

    [Test]
    public async Task AnAppWithNoDefinition_GetsNothing_AndTheOwnersTokenIsRefused()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "its drive", allowAnonymousReads: false, appId: appId,
            driveSlug: Odin.Test.Helpers.TestSlug.New(), driveTypeSlug: Odin.Test.Helpers.TestSlug.DriveType);
        var app = await AppSession.SetupAsync(owner,
            new PermissionSetGrantRequest { Drives = [], PermissionSet = new PermissionSet() }, knownAppId: appId);

        var restore = await app.RefitFor<IRefitAppDriveManagement>().RestoreGrants();
        Assert.That(restore.StatusCode, Is.EqualTo(HttpStatusCode.OK), restore.Error?.Content);
        Assert.That((restore.Content!.Widened, restore.Content.NeedTheOwner), Is.EqualTo((Empty, Empty)));

        var byOwner = await owner.RefitFor<IRefitAppDriveManagement>().RestoreGrants();
        Assert.That(byOwner.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "the owner's token is no app");
    }

    private static readonly System.Collections.Generic.List<PermissionedDrive> Empty = [];

    /// <summary>Sets an app's grant on one drive, or takes it away (null), keeping the rest.</summary>
    private async Task SetGrantAsync(OwnerSession owner, Guid appId, TargetDrive drive, DrivePermission? permission)
    {
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();
        var app = (await registrations.GetAppRegistration(appId, ctx))!;
        await registrations.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = appId,
            PermissionSet = app.Grant.PermissionSet,
            Drives = app.Grant.DriveGrants.Select(g => g.PermissionedDrive)
                .Where(d => d.Drive != drive && d.Drive != SystemDriveConstants.TransientTempDrive)
                .Concat(permission is { } p ? [new PermissionedDrive { Drive = drive, Permission = p }] : [])
                .Select(d => new DriveGrantRequest { PermissionedDrive = d }).ToList()
        }, ctx);
    }
}
