#nullable enable
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Controllers.OwnerToken.AppManagement;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Apps;
using Odin.Hosting.Tests._Universal.ApiClient.Owner.DriveManagement;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// A new identity's Chat isn't given the other apps' drives: not Feed's, the Contact and Profile drives, nor the mini apps'
/// (Location, Vault, Email, WebDrop, Filesync, Photos), whether setup makes them or the owner's browser does later.
/// Each of those apps acts on its own token.
/// </summary>
[TestFixture]
public class ChatHasNoOtherAppsDrivesTests : V2Fixture
{
    // Chat's own drive is browser-made too (#2418), and its own to be granted
    private static readonly TargetDrive[] OtherAppsBrowserMadeDrives =
        PlatformApps.BrowserMadeDrives.Where(d => d.AppId != ChatApp.AppId).Select(d => d.TargetDrive).ToArray();

    private static readonly TargetDrive[] OtherAppsDrives =
    [
        FeedApp.FeedDrive, FeedApp.PublicPostsChannelDrive, ContactsApp.ContactDrive, ContactsApp.ProfileDrive, WebDropApp.WebDropDrive,
        ..OtherAppsBrowserMadeDrives
    ];

    [Test]
    public async Task ChatIsNotGrantedTheOtherAppsDrives_NorWhenTheBrowserMakesThem()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();

        // A new identity's Chat is registered when the owner's browser makes the Chat drive (#2418): first, here, while
        // the other apps' browser-made drives are still to come
        Assert.That(await frodo.Admin.IsAppRegistered(ChatApp.AppId), Is.False, "Chat waits for its drive");
        var chatDrive = (await ZkOwnerSteps.Client(frodo).GetMissingDrives()).Content!.Single(d => d.TargetDrive == ChatApp.ChatDrive);
        chatDrive.ZkKeys = ZkBrowser.MakeDriveKeys(chatDrive.TargetDrive.Alias, zkMasterKey).Request;
        var created = await frodo.RefitFor<IRefitDriveManagement>().CreateDrive(chatDrive);
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), created.Error?.Content);

        var before = await frodo.Admin.GetRegisteredApp(ChatApp.AppId);
        Assert.That(Grants(before).Select(g => g.Drive), Has.None.AnyOf(OtherAppsDrives), "none when it is registered");
        Assert.That(before.Grant.PermissionSet.Keys, Is.SupersetOf(new[]
        {
            PermissionKeys.ManageFeed, PermissionKeys.PublishStaticContent, PermissionKeys.ReadWhoIFollow,
            PermissionKeys.ReadMyFollowers, PermissionKeys.ManageContacts, PermissionKeys.ManageCircleMembership
        }));

        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);

        Assert.That((await frodo.Admin.GetDrives()).Select(d => d.TargetDriveInfo), Is.SupersetOf(OtherAppsBrowserMadeDrives),
            "arrange: the browser made the other apps' drives");
        Assert.That(Grants(await frodo.Admin.GetRegisteredApp(ChatApp.AppId)).Select(g => g.Drive), Has.None.AnyOf(OtherAppsDrives),
            "nor once the browser has made its drives");
    }

    /// <summary>
    /// The browser making a drive restores only its own app's declared grants (Provisioner.EnsureAppOfBrowserMadeDriveAsync),
    /// which holds while no app's definition grants another app's browser-made drive.
    /// </summary>
    [Test]
    public void NoAppsDefinitionGrantsAnotherAppsBrowserMadeDrive()
    {
        var offending = PlatformApps.All
            .SelectMany(app => app.Grants.Concat(app.CircleMemberGrants ?? [])
                .Where(g => PlatformApps.BrowserMadeDrives.Any(d => d.TargetDrive == g.Drive && d.AppId != app.AppId))
                .Select(g => $"{app.Name} on {g.Drive}"))
            .ToList();
        Assert.That(offending, Is.Empty);
    }

    /// <summary>
    /// An older identity's Chat holds grants on browser-made drives it doesn't own, and the login's backfill locks its copy
    /// of each drive's key, as for the drive's own app.
    /// </summary>
    [Test]
    public async Task AnOlderIdentitysChat_GetsItsCopyOfEachBrowserMadeDrivesKey_FromTheBackfill()
    {
        // The older identity keeps its Server Share Chat drive (#2418); the browser makes the other apps' drives it lacks
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await GiveTheChatDriveAnOlderIdentityHasAsync(frodo);
        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        var browserMade = OtherAppsBrowserMadeDrives.ToList();
        await SetAppDriveGrantsAsync(frodo, ChatApp.AppId, browserMade.Select(d => (d, DrivePermission.ReadWrite)).ToArray());

        var aliases = browserMade.Select(d => d.Alias.Value).ToHashSet();
        var chatKeys = (await ZkAppSteps.GetAppKeysAsync(frodo)).Single(a => a.AppId == ChatApp.AppId);
        Assert.That(chatKeys.Drives.Where(d => aliases.Contains(d.DriveId)).Select(d => (d.IsZeroKnowledge, d.HasAppCopy)),
            Is.EqualTo(Enumerable.Repeat((true, false), aliases.Count)), "listed for the backfill, with no copy yet");

        await ZkAppSteps.BackfillAsync(frodo, ChatApp.AppId, zkMasterKey);

        chatKeys = (await ZkAppSteps.GetAppKeysAsync(frodo)).Single(a => a.AppId == ChatApp.AppId);
        Assert.That(chatKeys.Drives.Where(d => aliases.Contains(d.DriveId)).Select(d => d.HasAppCopy),
            Is.EqualTo(Enumerable.Repeat(true, aliases.Count)), "the backfill locked a copy of each for Chat");
    }

    private static (TargetDrive Drive, DrivePermission Permission)[] Grants(RedactedAppRegistration app) =>
        app.Grant.DriveGrants.Select(g => (g.PermissionedDrive.Drive, g.PermissionedDrive.Permission)).ToArray();
}
