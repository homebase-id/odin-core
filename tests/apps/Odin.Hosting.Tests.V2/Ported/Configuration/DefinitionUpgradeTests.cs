#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Configuration.VersionUpgrade.Version23tov24;
using Odin.Services.Drives;
using Odin.Test.Helpers;

namespace Odin.Hosting.Tests.V2.Ported.Configuration;

/// <summary>
/// v23 → v24: a pre-installed or core app gets the permission keys and drive grants its definition gained since it was registered, and
/// keeps everything else it holds.
/// </summary>
[TestFixture]
public class DefinitionUpgradeTests : V2Fixture
{
    // Two keys Chat's definition lists, which an identity registered before they were added lacks
    private static readonly int[] Gained = [PermissionKeys.ManageContacts, PermissionKeys.SendIntroductions];

    [Test]
    public async Task TheUpgrade_GivesAPreinstalledOrCoreAppTheKeysItsDefinitionGained_AndKeepsItsDrivesAndOtherKeys()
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

        var provisioner = scope.Resolve<Provisioner>();
        var behind = await provisioner.AppsBehindTheirDefinitionsAsync(ctx);
        Assert.That(behind.Select(a => a.App.Name), Is.EqualTo(new[] { chat.Name }), "Chat is the one app behind");
        Assert.That(behind.Single().Keys, Is.EquivalentTo(Gained), "by the two keys");

        var migration = scope.Resolve<V23ToV24VersionMigrationService>();
        await migration.GrantWhatDefinitionsDeclareAsync(ctx, CancellationToken.None);
        await migration.GrantWhatDefinitionsDeclareAsync(ctx, CancellationToken.None);
        Assert.That(await provisioner.AppsBehindTheirDefinitionsAsync(ctx), Is.Empty);

        var after = await registrations.GetAppRegistration(ChatApp.AppId, ctx);
        Assert.That(after!.Grant.PermissionSet.Keys,
            Is.EquivalentTo(ChatApp.Definition.Permissions.Keys.Append(ownersKey)),
            "the gained keys added once, and the owner's own key kept");
        Assert.That(DrivesOf(after), Is.EquivalentTo(drivesBefore), "Chat's drives, their permissions and keys as they were");
    }

    [TestCase(false, TestName = "TheUpgrade_WidensADeclaredDriveGrantTheAppHoldsLessOf")]
    [TestCase(true, TestName = "TheUpgrade_AddsADeclaredDriveGrantTheAppHoldsNoneOf")]
    public async Task TheUpgrade_GivesTheDeclaredDriveGrants(bool removed)
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();

        // Feed's grant on its own drive as an older identity has it: Read and Write, not the ReadWrite it declares; or none
        var declared = FeedApp.Definition.Grants.Single(g => g.Drive == FeedApp.FeedDrive).Permission;
        await SetDriveAsync(registrations, FeedApp.AppId, FeedApp.FeedDrive, removed ? null : DrivePermission.Read | DrivePermission.Write, ctx);

        var migration = scope.Resolve<V23ToV24VersionMigrationService>();
        await migration.GrantWhatDefinitionsDeclareAsync(ctx, CancellationToken.None);

        Assert.That(DrivesOf(await registrations.GetAppRegistration(FeedApp.AppId, ctx)).Single(d => d.Item1 == FeedApp.FeedDrive),
            Is.EqualTo((FeedApp.FeedDrive, declared, true)), "the declared permission, with the drive's key");
        Assert.That(await scope.Resolve<Provisioner>().AppsBehindTheirDefinitionsAsync(ctx), Is.Empty);
    }

    [Test]
    public async Task AWidenedGrant_KeepsTheTemporalReadWindowTheOwnerSet()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();
        await SetDriveAsync(registrations, FeedApp.AppId, FeedApp.FeedDrive, DrivePermission.ConditionalTemporalRead, ctx,
            temporalReadWindowSeconds: 3600);

        await scope.Resolve<V23ToV24VersionMigrationService>().GrantWhatDefinitionsDeclareAsync(ctx, CancellationToken.None);

        var grant = (await registrations.GetAppRegistration(FeedApp.AppId, ctx))!.Grant.DriveGrants
            .Single(g => g.PermissionedDrive.Drive == FeedApp.FeedDrive).PermissionedDrive;
        Assert.That(grant.Permission.Includes(FeedApp.Definition.Grants.Single(g => g.Drive == FeedApp.FeedDrive).Permission),
            Is.True, $"not widened: {grant.Permission}");
        Assert.That(grant.TemporalReadWindowSeconds, Is.EqualTo(3600), "the owner's window");
    }

    [TestCase(false, TestName = "TheUpgrade_GivesNoNewGrantOnAZeroKnowledgeDrive")]
    [TestCase(true, TestName = "TheUpgrade_AddsNoReadToAGrantOnAZeroKnowledgeDrive")]
    public async Task TheUpgrade_LeavesReadOnAZeroKnowledgeDriveToTheOwnersBrowser(bool holdsWrite)
    {
        var (owner, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await ZkOwnerSteps.CreateMissingDrivesAsync(owner, zkMasterKey);
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();

        // Vault's own grant on its private drive taken off, or cut to Write: Read there comes only from the owner's browser
        await SetDriveAsync(registrations, VaultApp.AppId, VaultApp.VaultDrive, holdsWrite ? DrivePermission.Write : null, ctx);

        await scope.Resolve<V23ToV24VersionMigrationService>().GrantWhatDefinitionsDeclareAsync(ctx, CancellationToken.None);

        var vault = DrivesOf(await registrations.GetAppRegistration(VaultApp.AppId, ctx)).Where(d => d.Item1 == VaultApp.VaultDrive)
            .Select(d => d.Item2).ToList();
        if (holdsWrite)
        {
            Assert.That((vault.Single() & (DrivePermission.Read | DrivePermission.ConditionalTemporalRead), vault.Single().HasFlag(DrivePermission.Write)),
                Is.EqualTo((DrivePermission.None, true)), $"Read added on a zero-knowledge drive: {vault.Single()}");
        }
        else
        {
            Assert.That(vault, Is.Empty, "a new grant on a zero-knowledge drive");
        }
    }

    [Test]
    public async Task TheUpgrade_GivesNoGrantOnAnotherAppsDrive()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();

        // Chat declares the Moments app's drive, and Feed the Contacts app's: given up by the app itself, or never given
        await SetDriveAsync(registrations, ChatApp.AppId, MomentsApp.MomentsDrive, null, ctx);
        await SetDriveAsync(registrations, FeedApp.AppId, ContactsApp.ContactDrive, null, ctx);

        await scope.Resolve<V23ToV24VersionMigrationService>().GrantWhatDefinitionsDeclareAsync(ctx, CancellationToken.None);

        Assert.That(DrivesOf(await registrations.GetAppRegistration(ChatApp.AppId, ctx)).Select(d => d.Item1),
            Does.Not.Contain(MomentsApp.MomentsDrive));
        Assert.That(DrivesOf(await registrations.GetAppRegistration(FeedApp.AppId, ctx)).Select(d => d.Item1),
            Does.Not.Contain(ContactsApp.ContactDrive));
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
        var gained = MomentsApp.Definition.Permissions.Keys.Take(2).ToList();
        var moments = await registrations.GetAppRegistration(MomentsApp.AppId, ctx);
        await SetKeysAsync(registrations, moments!, moments!.Grant.PermissionSet.Keys.Except(gained), ctx);
        await registrations.RevokeAppAsync(MomentsApp.AppId, ctx);

        await scope.Resolve<V23ToV24VersionMigrationService>().GrantWhatDefinitionsDeclareAsync(ctx, CancellationToken.None);

        var after = await registrations.GetAppRegistration(MomentsApp.AppId, ctx);
        Assert.That(after!.IsRevoked, Is.True, "rewriting the grant mustn't lift the revocation");
        Assert.That(after.Grant.PermissionSet.Keys.Intersect(gained), Is.Empty, "a revoked app gets none of the keys");
    }

    [TestCase(false, TestName = "AnAppWithADriveKeyThatDoesntOpen_KeepsItsKeys_AndTheOthersStillGetTheirs")]
    [TestCase(true, TestName = "AnAppWithADamagedDriveKey_KeepsItsKeys_AndTheOthersStillGetTheirs")]
    public async Task AnAppWhoseGrantCantBeMadeAgain_KeepsItsKeys_AndTheOthersStillGetTheirs(bool damagedCiphertext)
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();
        var chat = await registrations.GetAppRegistration(ChatApp.AppId, ctx);
        await SetKeysAsync(registrations, chat!, chat!.Grant.PermissionSet.Keys.Except(Gained), ctx);
        var momentsGained = MomentsApp.Definition.Permissions.Keys.Take(1).ToList();
        var moments = await registrations.GetAppRegistration(MomentsApp.AppId, ctx);
        await SetKeysAsync(registrations, moments!, moments!.Grant.PermissionSet.Keys.Except(momentsGained), ctx);

        // The master-key copy of the Chat drive's key: locked with another key (its hash doesn't match), or with the
        // master key but its ciphertext damaged (the hash matches, the padding doesn't)
        var db = scope.Resolve<IdentityDatabase>();
        var record = await db.DrivesCached.GetAsync(ChatApp.ChatDrive.Alias);
        var copy = OdinSystemSerializer.Deserialize<SymmetricKeyEncryptedAes>(record!.MasterKeyEncryptedStorageKeyJson)!;
        if (damagedCiphertext)
        {
            copy.KeyEncrypted[15] ^= 1; // the first block's last byte flips the padding's last byte
        }
        else
        {
            copy = new SymmetricKeyEncryptedAes(ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray());
        }

        record.MasterKeyEncryptedStorageKeyJson = OdinSystemSerializer.Serialize(copy);
        await db.DrivesCached.UpsertAsync(record);
        ExpectErrorLogEvent("Not giving", count: 1);

        var migration = scope.Resolve<V23ToV24VersionMigrationService>();
        await migration.GrantWhatDefinitionsDeclareAsync(ctx, CancellationToken.None);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None),
            "one damaged drive mustn't hold back the steps after this one");

        Assert.That((await registrations.GetAppRegistration(ChatApp.AppId, ctx))!.Grant.PermissionSet.Keys,
            Is.EquivalentTo(chat.Grant.PermissionSet.Keys.Except(Gained)), "Chat keeps the keys it had");
        Assert.That((await registrations.GetAppRegistration(MomentsApp.AppId, ctx))!.Grant.PermissionSet.Keys,
            Is.SupersetOf(momentsGained), "the app after it still gets its keys");
    }

    [Test]
    public async Task AnAppWithAGrantOnADriveThatIsGone_KeepsItsKeys_AndTheOthersStillGetTheirs()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();
        var chat = await registrations.GetAppRegistration(ChatApp.AppId, ctx);
        await SetKeysAsync(registrations, chat!, chat!.Grant.PermissionSet.Keys.Except(Gained), ctx);

        // Moments lacks a key and holds a grant on a drive whose row is gone
        var gone = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(gone, "gone", allowAnonymousReads: false, driveSlug: TestSlug.New(),
            driveTypeSlug: TestSlug.DriveType);
        var momentsGained = MomentsApp.Definition.Permissions.Keys.Take(1).ToList();
        var moments = await registrations.GetAppRegistration(MomentsApp.AppId, ctx);
        await registrations.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = MomentsApp.AppId,
            PermissionSet = new PermissionSet(moments!.Grant.PermissionSet.Keys.Except(momentsGained)),
            Drives = moments.Grant.DriveGrants.Select(g => g.PermissionedDrive)
                .Append(new PermissionedDrive { Drive = gone, Permission = DrivePermission.Read })
                .Select(d => new DriveGrantRequest { PermissionedDrive = d }).ToList()
        }, ctx);
        await scope.Resolve<IdentityDatabase>().DrivesCached.DeleteAsync(gone.Alias);
        ExpectErrorLogEvent("Not giving", count: 1);

        await scope.Resolve<V23ToV24VersionMigrationService>().GrantWhatDefinitionsDeclareAsync(ctx, CancellationToken.None);

        Assert.That((await registrations.GetAppRegistration(MomentsApp.AppId, ctx))!.Grant.PermissionSet.Keys.Intersect(momentsGained),
            Is.Empty, "Moments keeps the keys it had");
        Assert.That((await registrations.GetAppRegistration(ChatApp.AppId, ctx))!.Grant.PermissionSet.Keys, Is.SupersetOf(Gained),
            "the other app still gets its keys");
    }

    [Test]
    public async Task AGainedTransitKey_BringsTheTransientDriveAndTheIcrKey()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();
        int[] transit = [PermissionKeys.UseTransitRead, PermissionKeys.UseTransitWrite];
        var moments = await registrations.GetAppRegistration(MomentsApp.AppId, ctx);
        await SetKeysAsync(registrations, moments!, moments!.Grant.PermissionSet.Keys.Except(transit), ctx);
        var before = await registrations.GetAppRegistration(MomentsApp.AppId, ctx);
        Assert.That(before!.Grant.HasIcrKey, Is.False, "precondition: without a transit key, no ICR key");
        Assert.That(DrivesOf(before).Select(d => d.Item1), Does.Not.Contain(SystemDriveConstants.TransientTempDrive),
            "precondition: nor the transient drive");

        await scope.Resolve<V23ToV24VersionMigrationService>().GrantWhatDefinitionsDeclareAsync(ctx, CancellationToken.None);

        var after = await registrations.GetAppRegistration(MomentsApp.AppId, ctx);
        Assert.That(after!.Grant.PermissionSet.Keys, Is.SupersetOf(transit));
        Assert.That(after.Grant.HasIcrKey, Is.True, "a transit key brings the ICR key, as at install");
        Assert.That(DrivesOf(after).Select(d => d.Item1), Does.Contain(SystemDriveConstants.TransientTempDrive),
            "and the transient drive");
    }

    [Test]
    public async Task TheUpgrade_GivesAnUninstalledAppNothing()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var registrations = scope.Resolve<AppRegistrationService>();
        var gained = MomentsApp.Definition.Permissions.Keys.Take(2).ToList();
        var moments = await registrations.GetAppRegistration(MomentsApp.AppId, ctx);
        await SetKeysAsync(registrations, moments!, moments!.Grant.PermissionSet.Keys.Except(gained), ctx);

        // An uninstall that failed after marking the app uninstalled leaves it registered
        await scope.Resolve<UninstalledApps>().AddAsync(MomentsApp.AppId);

        await scope.Resolve<V23ToV24VersionMigrationService>().GrantWhatDefinitionsDeclareAsync(ctx, CancellationToken.None);

        Assert.That((await registrations.GetAppRegistration(MomentsApp.AppId, ctx))!.Grant.PermissionSet.Keys.Intersect(gained),
            Is.Empty, "an app the owner is uninstalling gets none of the keys");
    }

    /// <summary>Sets an app's grant on one drive, or takes it away (null), keeping the rest.</summary>
    private static async Task SetDriveAsync(AppRegistrationService registrations, System.Guid appId, TargetDrive drive,
        DrivePermission? permission, IOdinContext ctx, long? temporalReadWindowSeconds = null)
    {
        var app = (await registrations.GetAppRegistration(appId, ctx))!;
        await registrations.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = appId,
            PermissionSet = app.Grant.PermissionSet,
            Drives = app.Grant.DriveGrants.Select(g => g.PermissionedDrive)
                .Where(d => d.Drive != drive && d.Drive != SystemDriveConstants.TransientTempDrive)
                .Concat(permission is { } p
                    ? [new PermissionedDrive { Drive = drive, Permission = p, TemporalReadWindowSeconds = temporalReadWindowSeconds }]
                    : [])
                .Select(d => new DriveGrantRequest { PermissionedDrive = d }).ToList()
        }, ctx);
    }

    private static Task SetKeysAsync(AppRegistrationService registrations, RedactedAppRegistration app,
        IEnumerable<int> keys, IOdinContext ctx) =>
        registrations.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = app.AppId,
            PermissionSet = new PermissionSet(keys),
            // Not the transient drive: the grant adds it back for an app that uses transit
            Drives = app.Grant.DriveGrants.Where(g => g.PermissionedDrive.Drive != SystemDriveConstants.TransientTempDrive)
                .Select(g => new DriveGrantRequest { PermissionedDrive = g.PermissionedDrive }).ToList()
        }, ctx);

    private static List<(TargetDrive, DrivePermission, bool)> DrivesOf(RedactedAppRegistration? app) =>
        app!.Grant.DriveGrants.Select(g => (g.PermissionedDrive.Drive, g.PermissionedDrive.Permission, g.HasStorageKey)).ToList();
}
