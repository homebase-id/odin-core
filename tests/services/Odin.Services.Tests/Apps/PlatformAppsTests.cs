using System;
using System.Linq;
using NUnit.Framework;
using Odin.Services.Apps.Platform;
using Odin.Services.Drives;

namespace Odin.Services.Tests.Apps;

[TestFixture]
public class PlatformAppsTests
{
    /// <summary>
    /// The app classes read each other's drives (Chat grants on Feed's, Feed on Chat's).  That only works while
    /// each class declares its drives above its <c>Definition</c>; a field moved below it reads as null here.
    /// </summary>
    [Test]
    public void EveryDriveAnAppDefinitionNamesIsSet()
    {
        foreach (var app in PlatformApps.All)
        {
            Assert.That(app.Drives.Select(d => d.TargetDrive), Has.None.Null, $"{app.Name}: drives");
            Assert.That(app.Grants.Select(g => g.Drive), Has.None.Null, $"{app.Name}: grants");
            Assert.That((app.CircleMemberGrants ?? []).Select(g => g.Drive), Has.None.Null,
                $"{app.Name}: circle-member grants");
            Assert.That(app.Circles.SelectMany(c => c.DriveGrants ?? []).Select(g => g.PermissionedDrive?.Drive),
                Has.None.Null, $"{app.Name}: circle grants");
        }
    }

    [Test]
    public void NoTwoSeededDrivesShareATargetDrive()
    {
        Assert.That(PlatformApps.SeededDrives.Select(d => d.TargetDrive), Is.Unique);
    }

    /// <summary>
    /// A new identity's Chat drive is Private (#2418), so the owner's browser makes it; Chat's other two drives stay
    /// Server Share, made at setup.
    /// </summary>
    [Test]
    public void TheChatDriveIsBrowserMadeAndPrivate_TheStickerAndListsDrivesAreMadeAtSetup()
    {
        Assert.That(PlatformApps.BrowserMadeDrives.Where(d => d.AppId == ChatApp.AppId).Select(d => (d.TargetDrive, d.SharingModel)),
            Is.EqualTo(new[] { (ChatApp.ChatDrive, DriveSharingModel.Private) }));
        Assert.That(PlatformApps.DrivesMadeAtSetup.Where(d => d.AppId == ChatApp.AppId).Select(d => (d.TargetDrive, d.SharingModel)),
            Is.EquivalentTo(new[]
            {
                (ChatApp.StickerDrive, DriveSharingModel.Collaborative), (ChatApp.ListsDrive, DriveSharingModel.Collaborative)
            }));
    }

    /// <summary>Mail is retired like the old Photo app: its drive is the owner's to delete.</summary>
    [Test]
    public void TheRetiredMailAppAndItsDriveAreNotPlatformOnes()
    {
        // Frozen copies: the constants were removed with the app.
        var mailAppId = Guid.Parse("6e8ecfff-7c15-40e4-94f4-d6e83bfb5857");
        var mailDrive = new TargetDrive
        {
            Alias = Guid.Parse("e69b5a48a663482fbfd846f3b0b143b0"),
            Type = Guid.Parse("2dfecc40311e41e5a12455e925144202")
        };

        Assert.That(Reserved.IsSystemDrive(mailDrive.Alias), Is.False);
        Assert.That(PlatformApps.DefinitionOf(mailDrive), Is.Null);
        Assert.That(PlatformApps.Find(mailAppId), Is.Null);
        Assert.That(Reserved.IsPlatformApp(mailAppId), Is.False);
        Assert.That(Reserved.IsOptionalPlatformApp(mailAppId), Is.False);
    }
}
