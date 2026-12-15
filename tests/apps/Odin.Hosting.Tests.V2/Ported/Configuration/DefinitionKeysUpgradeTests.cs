#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Exceptions;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Configuration.VersionUpgrade.Version23tov24;
using Odin.Services.Drives;

namespace Odin.Hosting.Tests.V2.Ported.Configuration;

/// <summary>
/// v23 → v24: a pre-installed or core app gets the permission keys its definition gained since it was registered, and
/// keeps everything else it holds.
/// </summary>
[TestFixture]
public class DefinitionKeysUpgradeTests : V2Fixture
{
    // Two keys Chat's definition lists, which an identity registered before they were added lacks
    private static readonly int[] Gained = [PermissionKeys.ManageContacts, PermissionKeys.SendIntroductions];

    [Test]
    public async Task TheUpgrade_GivesABuiltInAppTheKeysItsDefinitionGained_AndKeepsItsDrivesAndOtherKeys()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();

        // A key the definition doesn't list, which the owner gave Chat on the console's permission page
        var ownersKey = PermissionKeys.All.First(k => !ChatApp.Definition.Permissions.Keys.Contains(k));
        var chat = await registrations.GetAppRegistration(ChatApp.AppId, ctx);
        await SetKeysAsync(registrations, chat!,
            chat!.Grant.PermissionSet.Keys.Except(Gained).Append(ownersKey), ctx);
        var drivesBefore = DrivesOf(await registrations.GetAppRegistration(ChatApp.AppId, ctx));

        var migration = scope.Resolve<V23ToV24VersionMigrationService>();
        Assert.ThrowsAsync<OdinSystemException>(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None),
            "validation must not pass while Chat lacks keys its definition lists");

        await migration.AddDefinitionKeysAsync(ctx, CancellationToken.None);
        await migration.AddDefinitionKeysAsync(ctx, CancellationToken.None);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));

        var after = await registrations.GetAppRegistration(ChatApp.AppId, ctx);
        Assert.That(after!.Grant.PermissionSet.Keys,
            Is.EquivalentTo(ChatApp.Definition.Permissions.Keys.Append(ownersKey)),
            "the gained keys added once, and the owner's own key kept");
        Assert.That(DrivesOf(after), Is.EquivalentTo(drivesBefore), "Chat's drives, their permissions and keys as they were");
    }

    [Test]
    public async Task AnIdentityTwoVersionsBehind_RunsTheStepInTheSameUpgrade()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();
        var chat = await registrations.GetAppRegistration(ChatApp.AppId, ctx);
        await SetKeysAsync(registrations, chat!, chat!.Grant.PermissionSet.Keys.Except(Gained), ctx);
        await scope.Resolve<TenantConfigService>().ForceVersionNumberAsync(22);

        await RunUpgradeAsync(owner);

        Assert.That((await registrations.GetAppRegistration(ChatApp.AppId, ctx))!.Grant.PermissionSet.Keys, Is.SupersetOf(Gained),
            "one run takes the identity through v23 and then this step");
    }

    [Test]
    public async Task TheUpgrade_GivesARevokedAppNothing()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();
        var chat = await registrations.GetAppRegistration(ChatApp.AppId, ctx);
        await SetKeysAsync(registrations, chat!, chat!.Grant.PermissionSet.Keys.Except(Gained), ctx);
        await registrations.MarkRevokedAsync(ChatApp.AppId);

        var migration = scope.Resolve<V23ToV24VersionMigrationService>();
        await migration.AddDefinitionKeysAsync(ctx, CancellationToken.None);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));

        var after = await registrations.GetAppRegistration(ChatApp.AppId, ctx);
        Assert.That(after!.IsRevoked, Is.True, "rewriting the grant mustn't lift the revocation");
        Assert.That(after.Grant.PermissionSet.Keys, Is.Not.SupersetOf(Gained), "a revoked app gets no keys");
    }

    private static Task SetKeysAsync(AppRegistrationService registrations, RedactedAppRegistration app,
        IEnumerable<int> keys, IOdinContext ctx) =>
        registrations.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = app.AppId,
            PermissionSet = new PermissionSet(keys),
            Drives = app.Grant.DriveGrants.Select(g => new DriveGrantRequest { PermissionedDrive = g.PermissionedDrive }).ToList()
        }, ctx);

    private static List<(TargetDrive, DrivePermission, bool)> DrivesOf(RedactedAppRegistration? app) =>
        app!.Grant.DriveGrants.Select(g => (g.PermissionedDrive.Drive, g.PermissionedDrive.Permission, g.HasStorageKey)).ToList();
}
