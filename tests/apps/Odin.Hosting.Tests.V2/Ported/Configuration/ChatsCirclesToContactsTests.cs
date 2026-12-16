#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Core.Storage.Database.Identity;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Configuration;
using Odin.Services.Configuration.VersionUpgrade.Version23tov24;
using Odin.Services.Drives;
using Odin.Services.Membership.Circles;

namespace Odin.Hosting.Tests.V2.Ported.Configuration;

/// <summary>
/// v23 → v24, and again v24 → v25: the circles Chat's client made move to Contacts, which keeps the identity's people and general circles,
/// when Contacts holds what they grant.  The circles the platform declares stay where they are.
/// </summary>
[TestFixture]
public class ChatsCirclesToContactsTests : V2Fixture
{
    [Test]
    public async Task AProfileCircleChatMade_MovesToContacts_AndChatsOwnCircleStays()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var made = await ChatMadeACircleAsync(scope, "Neighbours", ContactsApp.ProfileDrive, DrivePermission.Read);
        var contactsBefore = await GrantOfAsync(owner, ContactsApp.AppId);

        var migration = scope.Resolve<V23ToV24VersionMigrationService>();
        await migration.MoveChatsCirclesToContactsAsync(ctx, CancellationToken.None);
        await migration.MoveChatsCirclesToContactsAsync(ctx, CancellationToken.None); // a second run finds nothing to move

        Assert.That(await GrantOfAsync(owner, ContactsApp.AppId), Is.EqualTo(contactsBefore), "Contacts' own grant unchanged");
        Assert.That((await owner.Admin.GetCircleDefinition(made)).AppId, Is.EqualTo(ContactsApp.AppId), "Neighbours is Contacts' now");
        Assert.That((await owner.Admin.GetCircleDefinition(ChatApp.ChatCircle.Id.Value)).AppId, Is.EqualTo(ChatApp.AppId),
            "Chat's own circle stays Chat's");
        Assert.That(await migration.ChatsCirclesForContactsAsync(), Is.Empty);
    }

    [Test]
    public async Task AnIdentityAtV23_MovesTheCircleInTheUpgrade()
    {
        var owner = await LoginAsOwner();
        var (scope, _) = await MigrationContextAsync(owner);
        var made = await ChatMadeACircleAsync(scope, "Neighbours", ContactsApp.ProfileDrive, DrivePermission.Read);
        await scope.Resolve<TenantConfigService>().ForceVersionNumberAsync(23);

        await RunUpgradeAsync(owner);

        Assert.That((await owner.Admin.GetCircleDefinition(made)).AppId, Is.EqualTo(ContactsApp.AppId));
    }

    /// <summary>
    /// v24 → v25 moves the circles again, which Chat's client made after the identity ran v24, and gives no grant back: a
    /// key the owner took off Contacts since stays off.
    /// </summary>
    [Test]
    public async Task AnIdentityAtV24_MovesACircleChatMadeSince_AndGivesNoGrantBack()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var made = await ChatMadeACircleAsync(scope, "Neighbours", ContactsApp.ProfileDrive, DrivePermission.Read);
        var registrations = scope.Resolve<AppRegistrationService>();
        var contacts = (await registrations.GetAppRegistration(ContactsApp.AppId, ctx))!;
        await registrations.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = ContactsApp.AppId,
            PermissionSet = new PermissionSet(contacts.Grant.PermissionSet.Keys.Where(k => k != PermissionKeys.SendIntroductions)),
            Drives = contacts.Grant.DriveGrants.Where(g => g.PermissionedDrive.Drive != SystemDriveConstants.TransientTempDrive)
                .Select(g => new DriveGrantRequest { PermissionedDrive = g.PermissionedDrive }).ToList()
        }, ctx);
        await scope.Resolve<TenantConfigService>().ForceVersionNumberAsync(24);

        await RunUpgradeAsync(owner);

        Assert.That((await owner.Admin.GetCircleDefinition(made)).AppId, Is.EqualTo(ContactsApp.AppId), "Neighbours is Contacts' now");
        Assert.That((await registrations.GetAppRegistration(ContactsApp.AppId, ctx))!.Grant.PermissionSet.Keys,
            Does.Not.Contain(PermissionKeys.SendIntroductions), "the key the owner took off stays off");
    }

    [TestCase("drive", TestName = "ACircleGrantingADriveContactsDoesntHold_StaysChats")]
    [TestCase("slug", TestName = "ACircleWhoseSlugContactsHasAlready_StaysChats")]
    [TestCase("revoked", TestName = "NothingMoves_WhileContactsIsRevoked")]
    [TestCase("uninstalled", TestName = "NothingMoves_WhileContactsIsBeingUninstalled")]
    [TestCase("key", TestName = "ACircleGrantingAKeyContactsDoesntHold_StaysChats")]
    [TestCase("individual", TestName = "AOnePersonCircle_StaysChats")]
    [TestCase("sharekey", TestName = "ACircleWithAShareKey_StaysChats")]
    public async Task ACircleThatCantMove_StaysChats(string why)
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var made = why == "drive"
            // Contacts holds nothing on Chat's drive: moving it would widen Contacts' own grant
            ? await ChatMadeACircleAsync(scope, "Chatters", ChatApp.ChatDrive, DrivePermission.Write | DrivePermission.React)
            // Contacts' Friends circle has this slug
            : await ChatMadeACircleAsync(scope, "My friends", ContactsApp.ProfileDrive, DrivePermission.Read,
                why == "slug" ? ContactsApp.FriendsCircle.Slug : null,
                // A key Chat holds and Contacts doesn't
                why == "key" ? new PermissionSet(PermissionKeys.ReadWhoIFollow) : null,
                why == "individual" ? CircleDesignation.Individual : CircleDesignation.Personal);
        if (why == "revoked")
        {
            await scope.Resolve<AppRegistrationService>().MarkRevokedAsync(ContactsApp.AppId);
        }

        if (why == "uninstalled")
        {
            await scope.Resolve<UninstalledApps>().AddAsync(ContactsApp.AppId);
        }

        if (why == "sharekey")
        {
            // Locked with Chat's zero-knowledge app key, which only Chat's devices hold
            await scope.Resolve<IdentityDatabase>().CircleCached.SetShareKeyAsync(made, new byte[64]);
        }

        var migration = scope.Resolve<V23ToV24VersionMigrationService>();
        await migration.MoveChatsCirclesToContactsAsync(ctx, CancellationToken.None);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None),
            "a circle that can't move mustn't hold back the steps after this one");

        Assert.That((await owner.Admin.GetCircleDefinition(made)).AppId, Is.EqualTo(ChatApp.AppId));
    }

    private static async Task<string> GrantOfAsync(OwnerSession owner, Guid appId)
    {
        var grant = (await owner.Admin.GetRegisteredApp(appId)).Grant;
        return string.Join("; ", grant.PermissionSet.Keys.Order()) + " | " + string.Join("; ", grant.DriveGrants
            .Select(g => $"{g.PermissionedDrive.Drive.Alias}:{g.PermissionedDrive.Permission}:{g.HasStorageKey}").Order());
    }

    // As Chat's client made one on an older identity, whose Chat held the Profile drive
    private static async Task<Guid> ChatMadeACircleAsync(ILifetimeScope scope, string name, TargetDrive drive,
        DrivePermission permission, OdinSlug? slug = null, PermissionSet? keys = null,
        CircleDesignation designation = CircleDesignation.Personal)
    {
        var circle = await scope.Resolve<CircleDefinitionService>().CreateAsync(CreateCircleRequest.ForApp(ChatApp.AppId,
            new CreateAppCircleRequest
            {
                Name = name,
                Description = "made by Chat's client",
                Slug = slug ?? default,
                Permissions = keys ?? new PermissionSet(),
                Designation = designation,
                // A one-person circle grants nothing: its member's other circles do
                DriveGrants = designation == CircleDesignation.Individual
                    ? []
                    : [new DriveGrantRequest { PermissionedDrive = new PermissionedDrive { Drive = drive, Permission = permission } }]
            }));
        return circle.Id;
    }
}
