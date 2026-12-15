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
public class ChatGrantsOnBrowserMadeDrivesTests : V2Fixture
{
    private static readonly TargetDrive[] OtherAppsDrives =
    [
        ContactsApp.ContactDrive, ContactsApp.ProfileDrive, WebDropApp.WebDropDrive, VaultApp.VaultDrive, EmailApp.EmailDrive,
        FilesyncApp.FilesyncDrive, PhotosApp.PhotosDrive, LocationApp.LocationDrive
    ];

    [Test]
    public async Task ChatIsNotGrantedTheOtherAppsDrives_NorWhenTheBrowserMakesThem()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();

        var before = await ChatAsync(frodo);
        Assert.That(Grants(before).Select(g => g.Drive), Has.None.AnyOf(OtherAppsDrives), "none at setup");
        Assert.That(Grants(before), Does.Contain((FeedApp.PublicPostsChannelDrive, DrivePermission.ReadWrite)),
            "Feed's drives are still Chat's to post with");
        Assert.That(before.Grant.PermissionSet.Keys, Is.SupersetOf(new[]
        {
            PermissionKeys.ManageFeed, PermissionKeys.PublishStaticContent, PermissionKeys.ReadWhoIFollow,
            PermissionKeys.ReadMyFollowers, PermissionKeys.ManageContacts, PermissionKeys.ManageCircleMembership
        }));

        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);

        Assert.That(Grants(await ChatAsync(frodo)).Select(g => g.Drive), Has.None.AnyOf(OtherAppsDrives),
            "nor once the browser has made its drives");
    }

    private static async Task<RedactedAppRegistration> ChatAsync(OwnerSession owner) =>
        (await owner.RefitFor<IRefitOwnerAppRegistration>().GetRegisteredApp(new GetAppRequest { AppId = ChatApp.AppId })).Content!;

    private static (TargetDrive Drive, DrivePermission Permission)[] Grants(RedactedAppRegistration app) =>
        app.Grant.DriveGrants.Select(g => (g.PermissionedDrive.Drive, g.PermissionedDrive.Permission)).ToArray();
}
