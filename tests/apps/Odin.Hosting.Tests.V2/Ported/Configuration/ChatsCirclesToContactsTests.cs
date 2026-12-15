#nullable enable
using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Services.Membership.Circles;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Configuration.VersionUpgrade.Version23tov24;
using Odin.Services.Drives;

namespace Odin.Hosting.Tests.V2.Ported.Configuration;

/// <summary>
/// v23 → v24: the circles Chat's client made move to Contacts, which keeps the identity's people and general circles.
/// Chat's own circle stays.
/// </summary>
[TestFixture]
public class ChatsCirclesToContactsTests : V2Fixture
{
    [Test]
    public async Task ACircleChatMade_MovesToContacts_AndChatsOwnCircleStays()
    {
        var owner = await LoginAsOwner();
        var made = await ChatMakesACircleAsync(owner, "Neighbours", slug: null);

        var (scope, ctx) = await MigrationContextAsync(owner);
        var migration = scope.Resolve<V23ToV24VersionMigrationService>();
        await migration.MoveChatsCirclesToContactsAsync(ctx, CancellationToken.None);
        await migration.MoveChatsCirclesToContactsAsync(ctx, CancellationToken.None); // a second run finds nothing to move

        Assert.That((await owner.Admin.GetCircleDefinition(made)).AppId, Is.EqualTo(ContactsApp.AppId), "Neighbours is Contacts' now");
        Assert.That((await owner.Admin.GetCircleDefinition(ChatApp.ChatCircle.Id.Value)).AppId, Is.EqualTo(ChatApp.AppId),
            "Chat's own circle stays Chat's");
        Assert.That(await migration.ChatsCirclesForContactsAsync(), Is.Empty);
    }

    [Test]
    public async Task ACircleWhoseSlugContactsHasAlready_StaysChats()
    {
        var owner = await LoginAsOwner();

        // Contacts' Friends circle has this slug
        var made = await ChatMakesACircleAsync(owner, "My friends", slug: ContactsApp.FriendsCircle.Slug.ToString());

        var (scope, ctx) = await MigrationContextAsync(owner);
        var migration = scope.Resolve<V23ToV24VersionMigrationService>();
        await migration.MoveChatsCirclesToContactsAsync(ctx, CancellationToken.None);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None),
            "a circle that can't move mustn't hold back the steps after this one");

        Assert.That((await owner.Admin.GetCircleDefinition(made)).AppId, Is.EqualTo(ChatApp.AppId));
    }

    private static async Task<Guid> ChatMakesACircleAsync(OwnerSession owner, string name, string? slug)
    {
        var chat = await AppSession.ForRegisteredAppAsync(owner, ChatApp.AppId);
        var create = await chat.RefitFor<IConnectionNetworkHttpClientApiV2>().CreateCircle(new CreateAppCircleRequest
        {
            Name = name,
            Description = "made by Chat's client",
            Slug = slug == null ? default : (OdinSlug)slug,
            DriveGrants =
            [
                new DriveGrantRequest
                {
                    PermissionedDrive = new PermissionedDrive
                        { Drive = ChatApp.ChatDrive, Permission = DrivePermission.Write | DrivePermission.React }
                }
            ]
        });
        Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"arrange: Chat's create failed: {create.Error?.Content}");
        return create.Content;
    }
}
