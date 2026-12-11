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
/// Chat is registered at identity creation, before the owner's browser makes the browser-made drives: it is
/// registered without its grants on those, is granted each when the browser makes it, and the login's backfill then
/// locks its copy of each drive's key, as for the drive's own app.
/// </summary>
[TestFixture]
public class ChatGrantsOnBrowserMadeDrivesTests : V2Fixture
{
    private static readonly (TargetDrive Drive, DrivePermission Permission)[] OnBrowserMadeDrives =
    [
        (VaultApp.VaultDrive, DrivePermission.Read | DrivePermission.Write),
        (EmailApp.EmailDrive, DrivePermission.Read | DrivePermission.Write),
        (FilesyncApp.FilesyncDrive, DrivePermission.ReadWrite),
        (PhotosApp.PhotosDrive, DrivePermission.ReadWrite),
        (LocationApp.LocationDrive, DrivePermission.ReadWrite)
    ];

    private static readonly (TargetDrive Drive, DrivePermission Permission)[] OnServerMadeDrives =
    [
        (FeedApp.PublicPostsChannelDrive, DrivePermission.ReadWrite),
        (WebDropApp.WebDropDrive, DrivePermission.Read | DrivePermission.Write)
    ];

    [Test]
    public async Task ChatIsGrantedEachBrowserMadeDriveWhenItIsMade_AndTheBackfillGivesItTheKeys()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();

        var before = await ChatAsync(frodo);
        Assert.That(Grants(before), Is.SupersetOf(OnServerMadeDrives), "granted the drives setup makes");
        Assert.That(Grants(before).Select(g => g.Drive), Has.None.AnyOf(OnBrowserMadeDrives.Select(d => d.Drive).ToArray()),
            "not the browser-made ones, which aren't there yet");
        Assert.That(before.Grant.PermissionSet.Keys, Is.SupersetOf(new[]
        {
            PermissionKeys.ManageFeed, PermissionKeys.PublishStaticContent, PermissionKeys.ReadWhoIFollow,
            PermissionKeys.ReadMyFollowers, PermissionKeys.ManageContacts, PermissionKeys.ManageCircleMembership
        }));

        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);

        var after = await ChatAsync(frodo);
        Assert.That(Grants(after), Is.SupersetOf(OnBrowserMadeDrives.Concat(OnServerMadeDrives)), "granted each once it is made");

        var chatKeys = (await ZkAppSteps.GetAppKeysAsync(frodo)).Single(a => a.AppId == ChatApp.AppId);
        var browserMade = OnBrowserMadeDrives.Select(d => d.Drive.Alias.Value).ToHashSet();
        Assert.That(chatKeys.Drives.Where(d => browserMade.Contains(d.DriveId)).Select(d => (d.IsZeroKnowledge, d.HasAppCopy)),
            Is.EqualTo(Enumerable.Repeat((true, false), browserMade.Count)), "listed for the backfill, with no copy yet");

        await ZkAppSteps.BackfillAsync(frodo, ChatApp.AppId, zkMasterKey);

        chatKeys = (await ZkAppSteps.GetAppKeysAsync(frodo)).Single(a => a.AppId == ChatApp.AppId);
        Assert.That(chatKeys.Drives.Where(d => browserMade.Contains(d.DriveId)).Select(d => d.HasAppCopy),
            Is.EqualTo(Enumerable.Repeat(true, browserMade.Count)), "the backfill locked a copy of each for Chat");
    }

    private static async Task<RedactedAppRegistration> ChatAsync(OwnerSession owner) =>
        (await owner.RefitFor<IRefitOwnerAppRegistration>().GetRegisteredApp(new GetAppRequest { AppId = ChatApp.AppId })).Content!;

    private static (TargetDrive Drive, DrivePermission Permission)[] Grants(RedactedAppRegistration app) =>
        app.Grant.DriveGrants.Select(g => (g.PermissionedDrive.Drive, g.PermissionedDrive.Permission)).ToArray();
}
