#nullable enable
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Controllers.OwnerToken.AppManagement;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Apps;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// A new identity's Chat isn't given the other apps' drives: not the Contact and Profile drives, nor the mini apps'
/// (Location, Vault, Email, WebDrop, Filesync, Photos), whether setup makes them or the owner's browser does later.
/// Each of those apps acts on its own token.
/// </summary>
[TestFixture]
public class ChatHasNoOtherAppsDrivesTests : V2Fixture
{
    private static readonly TargetDrive[] OtherAppsDrives =
    [
        ContactsApp.ContactDrive, ContactsApp.ProfileDrive, WebDropApp.WebDropDrive,
        ..PlatformApps.BrowserMadeDrives.Select(d => d.TargetDrive)
    ];

    [Test]
    public async Task ChatIsNotGrantedTheOtherAppsDrives_NorWhenTheBrowserMakesThem()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();

        var before = await frodo.Admin.GetRegisteredApp(ChatApp.AppId);
        Assert.That(Grants(before).Select(g => g.Drive), Has.None.AnyOf(OtherAppsDrives), "none at setup");
        Assert.That(Grants(before), Does.Contain((FeedApp.PublicPostsChannelDrive, DrivePermission.ReadWrite)),
            "Feed's drives are still Chat's to post with");
        Assert.That(before.Grant.PermissionSet.Keys, Is.SupersetOf(new[]
        {
            PermissionKeys.ManageFeed, PermissionKeys.PublishStaticContent, PermissionKeys.ReadWhoIFollow,
            PermissionKeys.ReadMyFollowers, PermissionKeys.ManageContacts, PermissionKeys.ManageCircleMembership
        }));

        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);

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
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        var browserMade = PlatformApps.BrowserMadeDrives.Select(d => d.TargetDrive).ToList();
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
