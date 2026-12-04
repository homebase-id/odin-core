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
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Configuration.VersionUpgrade.Version21tov22;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;

namespace Odin.Hosting.Tests.V2.Ported.Configuration;

/// <summary>
/// v21 -&gt; v22: the Lists drive is Chat's (docs/platform-apps-plan.md, decision 2).  An older identity holds it under the
/// Lists app, or the owner console from before drives were stamped; the upgrade moves it to Chat at Chat's address for it,
/// and gives Chat back any grant on it it declares and lost.
/// </summary>
[TestFixture]
public class ListsDriveToChatMigrationTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo];

    private static readonly TargetDrive Lists = WellKnownAppDrives.ListsDrive;
    private static readonly Guid ListsAppId = Guid.Parse("101c2134-c074-48b9-871b-944bb63548f7");

    [Test]
    public async Task ANewIdentitysListsDrive_IsChats()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var (scope, ctx) = await MigrationContextAsync(frodo);

        var drive = (await scope.Resolve<DriveManager>().GetDriveAsync(Lists.Alias))!;
        Assert.That(drive.AppId, Is.EqualTo(SystemAppConstants.ChatAppId));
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
        var oldOwner = heldBy == "lists-app" ? ListsAppId : SystemAppConstants.OwnerConsoleAppId;
        await driveManager.ApplyAddressAsync(Lists.Alias, oldOwner, (OdinSlug)"lists", (OdinSlug)"list", ctx);
        Assert.That((await driveManager.GetDriveAsync(Lists.Alias))!.AppId, Is.EqualTo(oldOwner), "precondition");

        var migration = scope.Resolve<V21ToV22VersionMigrationService>();
        Assert.ThrowsAsync<OdinSystemException>(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None),
            "validation must not pass while the Lists drive isn't Chat's");

        await migration.GiveListsDriveToChatAsync(ctx, CancellationToken.None);
        await migration.GiveListsDriveToChatAsync(ctx, CancellationToken.None);

        var drive = (await driveManager.GetDriveAsync(Lists.Alias))!;
        Assert.That(drive.AppId, Is.EqualTo(SystemAppConstants.ChatAppId));
        Assert.That(drive.DriveSlug, Is.EqualTo((OdinSlug)"lists"));
        Assert.That(drive.DriveTypeSlug, Is.EqualTo((OdinSlug)"list"));
        Assert.That((await driveManager.GetDrivesByAppIdAsync(ListsAppId, ctx)), Is.Empty, "the Lists app owns nothing");
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));
    }

    /// <summary>
    /// Chat's grants on the Lists drive follow it: one it declares and no longer holds -- a Lists uninstall took them with
    /// the drive -- is given back, app-level and circle-member, and a revoked Chat stays revoked.
    /// </summary>
    [Test]
    public async Task ChatGetsBackItsDeclaredGrantsOnTheListsDrive_AndStaysRevoked()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var (scope, ctx) = await MigrationContextAsync(frodo);
        var apps = scope.Resolve<AppRegistrationService>();
        var driveManager = scope.Resolve<DriveManager>();
        await driveManager.ApplyAddressAsync(Lists.Alias, ListsAppId, (OdinSlug)"lists", (OdinSlug)"list", ctx);

        var chat = (await apps.GetAppRegistration(SystemAppConstants.ChatAppId, ctx))!;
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
        await apps.RevokeAppAsync(chat.AppId, ctx);
        Assert.That(ListsGrant(await apps.GetAppRegistration(chat.AppId, ctx)), Is.Null, "precondition: no grant on Lists");

        await scope.Resolve<V21ToV22VersionMigrationService>().GiveListsDriveToChatAsync(ctx, CancellationToken.None);

        var after = (await apps.GetAppRegistration(chat.AppId, ctx))!;
        Assert.That(ListsGrant(after), Is.EqualTo(DrivePermission.ReadWrite), "Chat's app-level grant is back");
        Assert.That(after.IsRevoked, Is.True, "a revoked Chat stays revoked");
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

    private static DrivePermission? ListsGrant(RedactedAppRegistration? app) =>
        app?.Grant.DriveGrants.SingleOrDefault(g => g.PermissionedDrive.Drive == Lists)?.PermissionedDrive.Permission;
}
