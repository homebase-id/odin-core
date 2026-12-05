#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Services.Apps;
using Odin.Services.Apps.Builtin;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Configuration.VersionUpgrade.Version21tov22;
using Odin.Services.Drives;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;

namespace Odin.Hosting.Tests.V2.Ported.Configuration;

/// <summary>
/// v21 -&gt; v22: Chat gets its grants on the Contacts drive, Public Posts, WebDrop, Vault, Email, Filesync and Photos where the identity has
/// them, and its feed keys; the Photos circle's members react and comment.  Added to what is held, never taken away.
/// </summary>
[TestFixture]
public class ChatAndPhotosCircleGrantsMigrationTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    private const DrivePermission ReadAndWrite = DrivePermission.Read | DrivePermission.Write;
    private const DrivePermission ReadReactComment = DrivePermission.Read | DrivePermission.React | DrivePermission.Comment;

    private static readonly (TargetDrive Drive, DrivePermission Permission)[] Added =
    [
        (WellKnownAppDrives.ContactDrive, ReadAndWrite),
        (WellKnownAppDrives.PublicPostsChannelDrive, DrivePermission.ReadWrite),
        (WellKnownAppDrives.WebDropDrive, ReadAndWrite),
        (WellKnownAppDrives.VaultDrive, ReadAndWrite),
        (WellKnownAppDrives.EmailAppDrive, ReadAndWrite),
        (WellKnownAppDrives.FilesyncDrive, DrivePermission.ReadWrite),
        (WellKnownAppDrives.PhotobaseDrive, DrivePermission.ReadWrite)
    ];

    private static readonly int[] AddedKeys =
        [PermissionKeys.ManageFeed, PermissionKeys.PublishStaticContent, PermissionKeys.ReadWhoIFollow, PermissionKeys.ReadMyFollowers];

    [TestCase(false), TestCase(true)]
    public async Task ChatGetsItsGrantsAndKeys_AndThePhotosCircleAndItsMembersReactAndComment(bool chatRevoked)
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(frodo, sam);
        var enroll = await frodo.Connections.GrantCircle(BuiltinCircles.PhotobaseCircle.Id, sam.Identity);
        Assert.That(enroll.IsSuccessStatusCode, Is.True, enroll.Error?.Content);

        var (scope, ctx) = await MigrationContextAsync(frodo);
        var apps = scope.Resolve<AppRegistrationService>();
        await AsBeforeV22Async(scope, ctx);
        // Something of Chat's own, which the phase keeps: a stronger grant on WebDrop than it adds
        await SetChatGrantAsync(apps, ctx, WellKnownAppDrives.WebDropDrive, DrivePermission.ReadWrite);
        if (chatRevoked)
        {
            await apps.RevokeAppAsync(SystemAppConstants.ChatAppId, ctx);
        }

        var before = (await apps.GetAppRegistration(SystemAppConstants.ChatAppId, ctx))!;
        var migration = scope.Resolve<V21ToV22VersionMigrationService>();

        await migration.AddChatAndPhotosCircleGrantsAsync(ctx, CancellationToken.None);
        await migration.AddChatAndPhotosCircleGrantsAsync(ctx, CancellationToken.None);

        var after = (await apps.GetAppRegistration(SystemAppConstants.ChatAppId, ctx))!;
        foreach (var (drive, permission) in Added)
        {
            var held = GrantOn(after, drive);
            var expected = drive == WellKnownAppDrives.WebDropDrive ? DrivePermission.ReadWrite : permission;
            Assert.That(held, Is.EqualTo(expected), $"Chat's grant on {drive.Alias}");
        }

        Assert.That(after.Grant.PermissionSet.Keys, Is.SupersetOf(AddedKeys.Concat(before.Grant.PermissionSet.Keys)),
            "its keys added, none taken");
        foreach (var grant in before.Grant.DriveGrants.Where(g => Added.All(a => a.Drive != g.PermissionedDrive.Drive)))
        {
            Assert.That(GrantOn(after, grant.PermissionedDrive.Drive), Is.EqualTo(grant.PermissionedDrive.Permission),
                "every other grant as it was");
        }

        Assert.That(after.IsRevoked, Is.EqualTo(chatRevoked), "a revoked Chat stays revoked");

        var circle = (await scope.Resolve<CircleDefinitionService>().GetCircleAsync(BuiltinCircles.PhotobaseCircle.Id))!;
        Assert.That(PhotosGrant(circle.DriveGrants), Is.EqualTo(ReadReactComment));
        var samsGrant = (await frodo.Connections.GetConnectionInfo(sam.Identity)).Content!.AccessGrant.CircleGrants
            .Single(c => c.CircleId == BuiltinCircles.PhotobaseCircle.Id);
        Assert.That(PhotosGrant(samsGrant.DriveGrants.Select(g => new DriveGrantRequest { PermissionedDrive = g.PermissionedDrive })),
            Is.EqualTo(ReadReactComment), "and Sam holds that");

        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));
    }

    /// <summary>
    /// Before the owner's browser makes Vault, Email, Filesync and Photos, Chat gets only the drives that are there, and the
    /// Photos circle, which waits for its drive, isn't made.
    /// </summary>
    [Test]
    public async Task WithoutTheBrowserMadeDrives_ChatGetsOnlyTheDrivesThatAreThere()
    {
        var (frodo, _) = await ZeroKnowledgeFrodoAsync();
        var (scope, ctx) = await MigrationContextAsync(frodo);
        var apps = scope.Resolve<AppRegistrationService>();
        await AsBeforeV22Async(scope, ctx);

        var migration = scope.Resolve<V21ToV22VersionMigrationService>();
        await migration.AddChatAndPhotosCircleGrantsAsync(ctx, CancellationToken.None);

        var after = (await apps.GetAppRegistration(SystemAppConstants.ChatAppId, ctx))!;
        Assert.That(GrantOn(after, WellKnownAppDrives.ContactDrive), Is.EqualTo(ReadAndWrite));
        Assert.That(GrantOn(after, WellKnownAppDrives.PublicPostsChannelDrive), Is.EqualTo(DrivePermission.ReadWrite));
        Assert.That(GrantOn(after, WellKnownAppDrives.WebDropDrive), Is.EqualTo(ReadAndWrite));
        foreach (var drive in new[]
                 {
                     WellKnownAppDrives.VaultDrive, WellKnownAppDrives.EmailAppDrive, WellKnownAppDrives.FilesyncDrive,
                     WellKnownAppDrives.PhotobaseDrive
                 })
        {
            Assert.That(GrantOn(after, drive), Is.EqualTo(DrivePermission.None), $"no grant on the absent {drive.Alias}");
        }

        Assert.That(await scope.Resolve<CircleDefinitionService>().GetCircleAsync(BuiltinCircles.PhotobaseCircle.Id), Is.Null);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));
    }

    /// <summary>An uninstalled Photos isn't brought back: no circle made, no grant for Chat on its drive.</summary>
    [Test]
    public async Task AnUninstalledPhotosStaysUninstalled()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        Assert.That(await frodo.Admin.Uninstall(SystemAppConstants.PhotobaseAppId, deleteOwnedCirclesAndDrives: true),
            Is.EqualTo(HttpStatusCode.OK));
        await RunPurgeAsync(frodo);

        var (scope, ctx) = await MigrationContextAsync(frodo);
        await AsBeforeV22Async(scope, ctx);
        var migration = scope.Resolve<V21ToV22VersionMigrationService>();
        await migration.AddChatAndPhotosCircleGrantsAsync(ctx, CancellationToken.None);

        var chat = (await scope.Resolve<AppRegistrationService>().GetAppRegistration(SystemAppConstants.ChatAppId, ctx))!;
        Assert.That(GrantOn(chat, WellKnownAppDrives.PhotobaseDrive), Is.EqualTo(DrivePermission.None));
        Assert.That(GrantOn(chat, WellKnownAppDrives.FilesyncDrive), Is.EqualTo(DrivePermission.ReadWrite), "the others still come");
        Assert.That(await scope.Resolve<CircleDefinitionService>().GetDeclaredCircleAsync(BuiltinCircles.PhotobaseCircle), Is.Null);
        Assert.That(await frodo.Admin.IsAppRegistered(SystemAppConstants.PhotobaseAppId), Is.False);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));
    }

    /// <summary>
    /// The whole upgrade on Chat's ContactDrive grant: the ContactDrive phase leaves a v21 Chat's ReadWrite as it is, and
    /// phase 7, finding Read and Write held, adds nothing to it.
    /// </summary>
    [Test]
    public async Task AV21ChatsContactDriveReadWrite_IsKeptThroughTheUpgrade()
    {
        var (frodo, _) = await ZeroKnowledgeFrodoAsync();
        var (scope, ctx) = await MigrationContextAsync(frodo);
        var apps = scope.Resolve<AppRegistrationService>();
        await AsBeforeV22Async(scope, ctx);
        await SetChatGrantAsync(apps, ctx, WellKnownAppDrives.ContactDrive, DrivePermission.ReadWrite);

        var migration = scope.Resolve<V21ToV22VersionMigrationService>();
        await migration.LockContactDriveToReadAsync(ctx, CancellationToken.None);
        await migration.AddChatAndPhotosCircleGrantsAsync(ctx, CancellationToken.None);

        var chat = (await apps.GetAppRegistration(SystemAppConstants.ChatAppId, ctx))!;
        Assert.That(GrantOn(chat, WellKnownAppDrives.ContactDrive), Is.EqualTo(DrivePermission.ReadWrite));
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));
    }

    /// <summary>A Photos circle an install of Photos made, under an id of its own, is found by its slug.</summary>
    [Test]
    public async Task APhotosCircleUnderAnotherId_IsFoundBySlug()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        var (scope, ctx) = await MigrationContextAsync(frodo);
        var definitions = scope.Resolve<CircleDefinitionService>();

        // As an install made it: the tree's circle gone, one with the same address under another id
        await definitions.DeleteAsync(BuiltinCircles.PhotobaseCircle.Id, SystemAppConstants.PhotobaseAppId);
        var installedId = Guid.NewGuid();
        await definitions.CreateAsync(new CreateCircleRequest
        {
            Id = installedId,
            Name = "Photos",
            Slug = BuiltinCircles.PhotobaseCircle.Slug,
            Description = "installed first",
            AppId = SystemAppConstants.PhotobaseAppId,
            DriveGrants = [Grant(WellKnownAppDrives.PhotobaseDrive, DrivePermission.Read)],
            Permissions = new PermissionSet()
        });

        await scope.Resolve<V21ToV22VersionMigrationService>().AddChatAndPhotosCircleGrantsAsync(ctx, CancellationToken.None);

        var circle = (await definitions.GetCircleAsync(installedId))!;
        Assert.That(PhotosGrant(circle.DriveGrants), Is.EqualTo(ReadReactComment));
        Assert.That(await definitions.GetCircleAsync(BuiltinCircles.PhotobaseCircle.Id), Is.Null, "no second circle");
    }

    /// <summary>Only React and Comment are added: Read the owner took off the Photos circle stays off.</summary>
    [Test]
    public async Task APhotosCircleWithoutRead_GetsReactAndCommentOnly()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        var (scope, ctx) = await MigrationContextAsync(frodo);
        var definitions = scope.Resolve<CircleDefinitionService>();
        var photos = (await definitions.GetCircleAsync(BuiltinCircles.PhotobaseCircle.Id))!;
        photos.DriveGrants = [Grant(WellKnownAppDrives.PhotobaseDrive, DrivePermission.Write)];
        await scope.Resolve<CircleNetworkService>().UpdateCircleDefinitionAsync(photos, ctx);

        await scope.Resolve<V21ToV22VersionMigrationService>().AddChatAndPhotosCircleGrantsAsync(ctx, CancellationToken.None);

        var circle = (await definitions.GetCircleAsync(BuiltinCircles.PhotobaseCircle.Id))!;
        Assert.That(PhotosGrant(circle.DriveGrants), Is.EqualTo(DrivePermission.Write | DrivePermission.React | DrivePermission.Comment));
    }

    /// <summary>
    /// What an identity holds before v22: Chat without what the phase adds (Read alone on the Contacts drive), the Photos
    /// circle Read only.
    /// </summary>
    private static async Task AsBeforeV22Async(ILifetimeScope scope, IOdinContext ctx)
    {
        var apps = scope.Resolve<AppRegistrationService>();
        var chat = (await apps.GetAppRegistration(SystemAppConstants.ChatAppId, ctx))!;
        await apps.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = chat.AppId,
            PermissionSet = new PermissionSet(chat.Grant.PermissionSet.Keys.Except(AddedKeys)),
            Drives = chat.Grant.DriveGrants
                .Where(g => g.PermissionedDrive.Drive != SystemDriveConstants.TransientTempDrive &&
                            Added.All(a => a.Drive != g.PermissionedDrive.Drive))
                .Select(g => new DriveGrantRequest { PermissionedDrive = g.PermissionedDrive })
                .Append(Grant(WellKnownAppDrives.ContactDrive, DrivePermission.Read)).ToList()
        }, ctx);

        if (await scope.Resolve<CircleDefinitionService>().GetCircleAsync(BuiltinCircles.PhotobaseCircle.Id) is { } photos)
        {
            photos.DriveGrants = [Grant(WellKnownAppDrives.PhotobaseDrive, DrivePermission.Read)];
            await scope.Resolve<CircleNetworkService>().UpdateCircleDefinitionAsync(photos, ctx);
        }
    }

    private static async Task SetChatGrantAsync(AppRegistrationService apps, IOdinContext ctx, TargetDrive drive,
        DrivePermission permission)
    {
        var chat = (await apps.GetAppRegistration(SystemAppConstants.ChatAppId, ctx))!;
        await apps.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = chat.AppId,
            PermissionSet = chat.Grant.PermissionSet,
            Drives = chat.Grant.DriveGrants
                .Where(g => g.PermissionedDrive.Drive != SystemDriveConstants.TransientTempDrive && g.PermissionedDrive.Drive != drive)
                .Select(g => new DriveGrantRequest { PermissionedDrive = g.PermissionedDrive })
                .Append(Grant(drive, permission)).ToList()
        }, ctx);
    }

    private static DrivePermission GrantOn(RedactedAppRegistration app, TargetDrive drive) =>
        app.Grant.DriveGrants.Where(g => g.PermissionedDrive.Drive == drive)
            .Aggregate(DrivePermission.None, (p, g) => p | g.PermissionedDrive.Permission);

    private static DrivePermission? PhotosGrant(System.Collections.Generic.IEnumerable<DriveGrantRequest> grants) =>
        grants.SingleOrDefault(g => g.PermissionedDrive.Drive == WellKnownAppDrives.PhotobaseDrive)?.PermissionedDrive.Permission;

    private static DriveGrantRequest Grant(TargetDrive drive, DrivePermission permission) =>
        new() { PermissionedDrive = new PermissionedDrive { Drive = drive, Permission = permission } };
}
