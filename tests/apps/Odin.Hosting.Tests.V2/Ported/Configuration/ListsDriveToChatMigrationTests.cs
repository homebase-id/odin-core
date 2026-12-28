#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Configuration.VersionUpgrade.Version21tov22;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;

namespace Odin.Hosting.Tests.V2.Ported.Configuration;

/// <summary>
/// v21 -&gt; v22: the Lists drive is Chat's.  An older identity holds it under the
/// Lists app, or the owner console from before drives were stamped; the upgrade moves it to Chat at Chat's address for it,
/// and gives Chat back any grant on it it declares and lost.
/// </summary>
[TestFixture]
public class ListsDriveToChatMigrationTests : V2Fixture
{
    /// <summary>
    /// The identities stand for ones made before the Chat drive was created Private (#2418): each keeps the Server Share
    /// Chat drive setup made, with the Chat circle and the Chat app's registration.
    /// </summary>
    protected override bool IdentitiesHaveAnOlderIdentitysChatDrive => true;

    protected override string[] HostIdentities => [Identities.Frodo];

    private static readonly TargetDrive Lists = ChatApp.ListsDrive;
    private static readonly Guid ListsAppId = Guid.Parse("101c2134-c074-48b9-871b-944bb63548f7");

    [Test]
    public async Task ANewIdentitysListsDrive_IsChats()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var (scope, ctx) = await MigrationContextAsync(frodo);

        var drive = (await scope.Resolve<DriveManager>().GetDriveAsync(Lists.Alias))!;
        Assert.That(drive.AppId, Is.EqualTo(ChatApp.AppId));
        Assert.That(drive.DriveSlug, Is.EqualTo((OdinSlug)"lists"));
        Assert.DoesNotThrowAsync(() => scope.Resolve<V21ToV22VersionMigrationService>().ValidateUpgradeAsync(ctx, CancellationToken.None));
    }

    [TestCase("lists-app"), TestCase("owner-console")]
    public async Task AnOlderIdentitysListsDrive_MovesToChat(string heldBy)
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var (scope, ctx) = await MigrationContextAsync(frodo);
        var driveManager = scope.Resolve<DriveManager>();

        // As an older identity has it: under the Lists app since v14, or the owner console's from before
        var oldOwner = heldBy == "lists-app" ? ListsAppId : OwnerConsoleApp.AppId;
        await driveManager.ApplyAddressAsync(Lists.Alias, oldOwner, (OdinSlug)"lists", (OdinSlug)"list", ctx);
        Assert.That((await driveManager.GetDriveAsync(Lists.Alias))!.AppId, Is.EqualTo(oldOwner), "precondition");

        var migration = scope.Resolve<V21ToV22VersionMigrationService>();
        var refused = Assert.ThrowsAsync<OdinSystemException>(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None),
            "validation must not pass while the Lists drive isn't Chat's");
        Assert.That(refused!.Message, Does.Contain("Lists drive"), "refused for another phase's data");

        await migration.GiveListsDriveToChatAsync(ctx, CancellationToken.None);
        await migration.GiveListsDriveToChatAsync(ctx, CancellationToken.None);

        var drive = (await driveManager.GetDriveAsync(Lists.Alias))!;
        Assert.That(drive.AppId, Is.EqualTo(ChatApp.AppId));
        Assert.That(drive.DriveSlug, Is.EqualTo((OdinSlug)"lists"));
        Assert.That(drive.DriveTypeSlug, Is.EqualTo((OdinSlug)"list"));
        Assert.That((await driveManager.GetDrivesByAppIdAsync(ListsAppId, ctx)), Is.Empty, "the Lists app owns nothing");
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));
    }

    /// <summary>
    /// Chat's grants on the Lists drive follow it: the one it declares and no longer holds -- a Lists uninstall took it with
    /// the drive -- is given back; a revoked Chat stays revoked.  Its circle members get nothing on Lists: Chat declares
    /// them only the Chat drive, and an older identity's member grant on Lists is kept, not added.
    /// </summary>
    [TestCase(false), TestCase(true)]
    public async Task ChatGetsBackItsDeclaredGrantsOnTheListsDrive(bool revoked)
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var (scope, ctx) = await MigrationContextAsync(frodo);
        var apps = scope.Resolve<AppRegistrationService>();
        var driveManager = scope.Resolve<DriveManager>();
        await driveManager.ApplyAddressAsync(Lists.Alias, ListsAppId, (OdinSlug)"lists", (OdinSlug)"list", ctx);

        var chat = (await apps.GetAppRegistration(ChatApp.AppId, ctx))!;
        await apps.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = chat.AppId,
            PermissionSet = chat.Grant.PermissionSet,
            Drives = chat.Grant.DriveGrants.Where(g => g.PermissionedDrive.Drive != Lists)
                .Select(g => new DriveGrantRequest { PermissionedDrive = g.PermissionedDrive }).ToList()
        }, ctx);
        await apps.UpdateAuthorizedCirclesAsync(new UpdateAuthorizedCirclesRequest
        {
            AppId = chat.AppId,
            AuthorizedCircles = chat.AuthorizedCircles ?? [],
            CircleMemberPermissionGrant = new PermissionSetGrantRequest
            {
                PermissionSet = chat.CircleMemberPermissionSetGrantRequest!.PermissionSet,
                Drives = chat.CircleMemberPermissionSetGrantRequest.Drives!.Where(g => g.PermissionedDrive.Drive != Lists).ToList()
            }
        }, ctx);
        if (revoked)
        {
            await apps.MarkRevokedAsync(chat.AppId);
        }

        Assert.That(ListsGrant(await apps.GetAppRegistration(chat.AppId, ctx)), Is.Null, "precondition: no grant on Lists");

        await scope.Resolve<V21ToV22VersionMigrationService>().GiveListsDriveToChatAsync(ctx, CancellationToken.None);

        var after = (await apps.GetAppRegistration(chat.AppId, ctx))!;
        Assert.That(ListsGrant(after), Is.EqualTo(DrivePermission.ReadWrite), "Chat's app-level grant is back");
        Assert.That(after.IsRevoked, Is.EqualTo(revoked), "a revoked Chat stays revoked, and only it");
        var memberGrant = after.CircleMemberPermissionSetGrantRequest?.Drives?.SingleOrDefault(g => g.PermissionedDrive.Drive == Lists);
        Assert.That(memberGrant, Is.Null, "Chat declares its circle members no grant on Lists");
    }

    [Test]
    public async Task AnIdentityWithNoListsDrive_PassesTheUpgrade()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var (scope, ctx) = await MigrationContextAsync(frodo);
        await scope.Resolve<TableDrivesCached>().DeleteAsync(Lists.Alias);
        Assert.That(await scope.Resolve<DriveManager>().GetDriveAsync(Lists.Alias), Is.Null, "precondition");

        var migration = scope.Resolve<V21ToV22VersionMigrationService>();
        Assert.DoesNotThrowAsync(() => migration.GiveListsDriveToChatAsync(ctx, CancellationToken.None));
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));
    }

    /// <summary>
    /// An owner who uninstalled the Lists app before v22 may still have its drive's deletion being purged: the system-drives
    /// pass, which now makes the drive for Chat, waits for the purge rather than failing, and the phase refuses until the
    /// drive is back, so v22 isn't recorded with Chat lacking its grants on it.  Then the drive is Chat's, with Chat's
    /// grants, and the Lists app is off the uninstalled list.
    /// </summary>
    [Test]
    public async Task AListsDriveStillBeingPurged_WaitsForThePurge_ThenIsChatsWithItsGrants()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var (scope, ctx) = await MigrationContextAsync(frodo);
        var driveManager = scope.Resolve<DriveManager>();
        var purges = scope.Resolve<DrivePurgeRegistry>();
        var uninstalled = scope.Resolve<UninstalledApps>();
        var apps = scope.Resolve<AppRegistrationService>();

        // As a Lists uninstall left it: the drive deleted, its purge running, Chat's grants on it gone
        var drive = (await driveManager.GetDriveAsync(Lists.Alias))!;
        var chat = (await apps.GetAppRegistration(ChatApp.AppId, ctx))!;
        await apps.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = chat.AppId,
            PermissionSet = chat.Grant.PermissionSet,
            Drives = chat.Grant.DriveGrants.Where(g => g.PermissionedDrive.Drive != Lists)
                .Select(g => new DriveGrantRequest { PermissionedDrive = g.PermissionedDrive }).ToList()
        }, ctx);
        await purges.SaveAsync(DrivePurge.For(drive, DrivePurgeKind.Delete));
        await scope.Resolve<TableDrivesCached>().DeleteAsync(Lists.Alias);
        await uninstalled.AddAsync(ListsAppId);

        var provisioner = scope.Resolve<Provisioner>();
        Assert.DoesNotThrowAsync(() => provisioner.EnsureDrivesAsync(ctx));
        Assert.That(await driveManager.GetDriveAsync(Lists.Alias), Is.Null, "made while its purge is still running");

        var migration = scope.Resolve<V21ToV22VersionMigrationService>();
        Assert.ThrowsAsync<OdinSystemException>(() => migration.GiveListsDriveToChatAsync(ctx, CancellationToken.None),
            "the phase passed while the drive was still being purged");

        // The purge ends after the upgrade's drives pass: the phase makes the drive itself
        await purges.RemoveAsync(Lists.Alias);
        await migration.GiveListsDriveToChatAsync(ctx, CancellationToken.None);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));

        Assert.That((await driveManager.GetDriveAsync(Lists.Alias))?.AppId, Is.EqualTo(ChatApp.AppId));
        Assert.That(ListsGrant(await apps.GetAppRegistration(chat.AppId, ctx)), Is.EqualTo(DrivePermission.ReadWrite),
            "Chat's grant on the drive is back");
        Assert.That(await uninstalled.ContainsAsync(ListsAppId), Is.False, "the Lists app is still marked uninstalled");
    }

    private static DrivePermission? ListsGrant(RedactedAppRegistration? app) =>
        app?.Grant.DriveGrants.SingleOrDefault(g => g.PermissionedDrive.Drive == Lists)?.PermissionedDrive.Permission;
}
