#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Exceptions;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Configuration.VersionUpgrade.Version21tov22;
using Odin.Services.Contacts;
using Odin.Services.Drives;
using Odin.Services.Apps.Platform;

namespace Odin.Hosting.Tests.V2.Ported.Connections;

/// <summary>
/// Feed and Mail hold only Read on the ContactDrive, so no client of theirs can write a contact file
/// directly and wipe the per-app data <see cref="ContactService"/> keeps; they write through the contact API
/// (#1614).  A new identity is registered that way, and v21 → v22 rewrites an older identity's grants.  Chat is
/// the exception: an older identity's Chat holds Read and Write, and v21 → v22 leaves its grant on the drive as it
/// is, adding what it lacks.  Feed is given no ManageContacts here: that key also manages connections, so it is a decision of its own.
/// </summary>
[TestFixture]
public class ContactDriveReadOnlyAppsTests : V2Fixture
{
    /// <summary>
    /// The identities stand for ones made before the Chat drive was created Private (#2418): each keeps the Server Share
    /// Chat drive setup made, with the Chat circle and the Chat app's registration.
    /// </summary>
    protected override bool IdentitiesHaveAnOlderIdentitysChatDrive => true;

    private static readonly TargetDrive ContactDrive = ContactsApp.ContactDrive;

    // The retired Mail app's id: an older identity may still hold its registration
    private static readonly Guid MailAppId = Guid.Parse("6e8ecfff-7c15-40e4-94f4-d6e83bfb5857");

    /// <summary>Feed's direct upload to the ContactDrive is refused; Chat, which holds Read and Write, may make one.</summary>
    [TestCase("feed", false), TestCase("chat", true)]
    public async Task ABuiltinApp_UploadsToTheContactDrive_OnlyWithWrite(string name, bool mayUpload)
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        if (name == "chat")
        {
            await SetAppDriveGrantsAsync(owner, ChatApp.AppId, (ContactDrive, DrivePermission.Read | DrivePermission.Write));
        }

        var app = await AppSession.ForRegisteredAppAsync(owner, name == "chat" ? ChatApp.AppId : FeedApp.AppId);

        var upload = await app.Drives.Writer.UploadNewMetadata(ContactDrive.Alias,
            SampleMetadataData.Create(fileType: ContactService.ContactFileType));
        Assert.That(upload.StatusCode, mayUpload ? Is.EqualTo(HttpStatusCode.OK) : Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task Chat_StillSavesAContact_ThroughTheContactApi()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SetAppDriveGrantsAsync(owner, ChatApp.AppId, (ContactDrive, DrivePermission.Read | DrivePermission.Write));
        var app = await AppSession.ForRegisteredAppAsync(owner, ChatApp.AppId);

        var create = await new V2ContactsClient(app.Identity, app.Factory).CreateAsync(new CreateContactRequest
        {
            Content = new ContactContent { OdinId = Identities.Sam, Name = new ContactName { DisplayName = "Sam" } }
        });
        Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.OK), "the contact API is the app's way to write a contact");
    }

    [Test]
    public async Task TheUpgrade_LocksFeedAndMailToRead_LeavesChat_AndKeepsEverythingElse()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var (scope, ctx) = await MigrationContextAsync(owner);
        var apps = scope.Resolve<AppRegistrationService>();

        // A v21 identity: Chat and Feed write the drive, and an old Mail registration, revoked, holds Write alone.
        await SetAppDriveGrantsAsync(apps, ctx, ChatApp.AppId, (ContactDrive, DrivePermission.ReadWrite));
        await RewindAsync(apps, FeedApp.AppId, ctx);
        await owner.Admin.RegisterApp(MailAppId, new PermissionSetGrantRequest
        {
            Drives = [Grant(ContactDrive, DrivePermission.Write), Grant(ContactsApp.ProfileDrive, DrivePermission.Read)],
            PermissionSet = new PermissionSet(PermissionKeys.ManageContacts)
        });
        await apps.RevokeAppAsync(MailAppId, ctx);
        var chatBefore = await apps.GetAppRegistration(ChatApp.AppId, ctx);
        var feedBefore = await apps.GetAppRegistration(FeedApp.AppId, ctx);

        var migration = scope.Resolve<V21ToV22VersionMigrationService>();
        Assert.ThrowsAsync<OdinSystemException>(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None),
            "validation must not pass while Feed or Mail can write the ContactDrive");

        await migration.LockContactDriveToReadAsync(ctx, CancellationToken.None);
        await migration.LockContactDriveToReadAsync(ctx, CancellationToken.None);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));

        var chat = await apps.GetAppRegistration(ChatApp.AppId, ctx);
        Assert.That(chat!.Grant.DriveGrants.Select(g => g.PermissionedDrive),
            Is.EquivalentTo(chatBefore!.Grant.DriveGrants.Select(g => g.PermissionedDrive)),
            "Chat's drive grants are kept, its ContactDrive ReadWrite included");
        Assert.That(chat.Grant.PermissionSet.Keys, Is.EquivalentTo(chatBefore.Grant.PermissionSet.Keys), "the keys are kept");

        var feed = await apps.GetAppRegistration(FeedApp.AppId, ctx);
        Assert.That(ContactPermission(feed!), Is.EqualTo(DrivePermission.Read));
        Assert.That(feed!.Grant.PermissionSet.Keys, Is.EquivalentTo(feedBefore!.Grant.PermissionSet.Keys), "no key is added");

        var mail = await apps.GetAppRegistration(MailAppId, ctx);
        Assert.That(ContactPermission(mail!), Is.EqualTo(DrivePermission.Read),
            "a ContactDrive grant of Write alone becomes Read, which carries the storage key ContactService needs");
        Assert.That(mail!.IsRevoked, Is.True, "a revoked app is rewritten, and stays revoked");
    }

    /// <summary>
    /// Mail is being retired, and an identity made since it left the provisioned apps holds no Mail registration: the
    /// phase locks Feed, registers nothing for Mail, and validates.
    /// </summary>
    [Test]
    public async Task TheUpgrade_WithNoMailRegistration_LocksFeed_AndRegistersNoMail()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var (scope, ctx) = await MigrationContextAsync(owner);
        var apps = scope.Resolve<AppRegistrationService>();
        Assert.That(await apps.GetAppRegistration(MailAppId, ctx), Is.Null, "precondition: a new identity has no Mail registration");

        await RewindAsync(apps, FeedApp.AppId, ctx);

        var migration = scope.Resolve<V21ToV22VersionMigrationService>();
        await migration.LockContactDriveToReadAsync(ctx, CancellationToken.None);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));

        Assert.That(ContactPermission((await apps.GetAppRegistration(FeedApp.AppId, ctx))!), Is.EqualTo(DrivePermission.Read));
        Assert.That(await apps.GetAppRegistration(MailAppId, ctx), Is.Null, "the upgrade registered Mail");
    }

    /// <summary>Puts a provisioned app back to a v21 grant: ReadWrite on the ContactDrive.</summary>
    private static async Task RewindAsync(AppRegistrationService apps, Guid appId, IOdinContext ctx)
    {
        var app = await apps.GetAppRegistration(appId, ctx);
        Assert.That(ContactPermission(app!), Is.Not.EqualTo(DrivePermission.ReadWrite), "precondition: a new identity's app holds less");

        await apps.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = appId,
            PermissionSet = new PermissionSet(app!.Grant.PermissionSet.Keys),
            Drives = app.Grant.DriveGrants
                .Select(g => g.PermissionedDrive.Drive == ContactDrive
                    ? Grant(ContactDrive, DrivePermission.ReadWrite)
                    : new DriveGrantRequest { PermissionedDrive = g.PermissionedDrive })
                .ToList()
        }, ctx);
    }

    private static DrivePermission ContactPermission(RedactedAppRegistration app) =>
        app.Grant.DriveGrants.Single(g => g.PermissionedDrive.Drive == ContactDrive).PermissionedDrive.Permission;

    private static DriveGrantRequest Grant(TargetDrive drive, DrivePermission permission) => new()
    {
        PermissionedDrive = new PermissionedDrive { Drive = drive, Permission = permission }
    };
}
