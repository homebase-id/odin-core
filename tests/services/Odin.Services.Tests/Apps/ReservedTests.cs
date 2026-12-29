using System;
using System.Linq;
using NUnit.Framework;
using Odin.Core;
using Odin.Services.Apps.Platform;
using Odin.Services.Configuration.VersionUpgrade.Version19tov20;
using Odin.Services.Configuration.VersionUpgrade.Version20tov21;

namespace Odin.Services.Tests.Apps;

[TestFixture]
public class ReservedTests
{
    [Test]
    public void SystemAppsAreTheOwnerConsoleAndTheSixCoreApps()
    {
        Assert.That(Reserved.IsSystemApp(OwnerConsoleApp.AppId), Is.True, "owner console");
        foreach (var app in CoreApps.Apps)
        {
            Assert.That(Reserved.IsSystemApp(app.AppId), Is.True, app.Name);
        }

        Assert.That(CoreApps.Apps, Has.Count.EqualTo(6));
        Assert.That(Reserved.IsSystemApp(VaultApp.AppId), Is.False, "Vault is pre-installed, not a system app");
        Assert.That(Reserved.IsSystemApp(Guid.NewGuid()), Is.False);
    }

    /// <summary>The drives the server decides for are the core apps': no pre-installed or known app's, though those are system drives too.</summary>
    [Test]
    public void ACoreAppsDriveIsEachDriveOfACoreApp_NoOtherAppsDriveIs()
    {
        foreach (var drive in CoreApps.Apps.SelectMany(a => a.Drives))
        {
            Assert.That(Reserved.IsCoreAppDrive(drive.TargetDrive.Alias.Value), Is.True, drive.Name);
        }

        foreach (var drive in PlatformApps.AllDrives.Where(d => !CoreApps.Contains(d.AppId!.Value)))
        {
            Assert.That(Reserved.IsCoreAppDrive(drive.TargetDrive.Alias.Value), Is.False, drive.Name);
        }

        Assert.That(Reserved.IsCoreAppDrive(ChatApp.ChatDrive.Alias.Value), Is.True, "Chat's, the one a browser makes");
        Assert.That((Reserved.IsSystemDrive(VaultApp.VaultDrive.Alias.Value), Reserved.IsCoreAppDrive(VaultApp.VaultDrive.Alias.Value)),
            Is.EqualTo((true, false)), "Vault's is a system drive, and not a core app's: its app's request decides for it");
        Assert.That(Reserved.IsCoreAppDrive(Guid.NewGuid()), Is.False);
    }

    [Test]
    public void APlatformAppsSlugIsReservedAgainstEveryOtherApp()
    {
        foreach (var app in PlatformApps.All)
        {
            Assert.That(Reserved.AppSlugReservedForAnother(app.AppSlug, app.AppId), Is.Null, $"{app.Name}: its own");
            Assert.That(Reserved.AppSlugReservedForAnother(app.AppSlug, Guid.NewGuid())?.AppId, Is.EqualTo(app.AppId), app.Name);
        }

        Assert.That(Reserved.AppSlugReservedForAnother(new OdinSlug("notplatform"), Guid.NewGuid()), Is.Null);
    }

    [Test]
    public void APlatformAppsDrivesAndCirclesAreReservedAgainstEveryOtherApp()
    {
        foreach (var app in PlatformApps.All)
        {
            foreach (var drive in app.Drives)
            {
                var id = drive.TargetDrive.Alias.Value;
                Assert.That(Reserved.IsDriveIdReservedForAnother(id, Guid.NewGuid()), Is.True, $"{app.Name}: drive {drive.Name}");
            }

            foreach (var circle in app.Circles)
            {
                Assert.That(Reserved.IsCircleIdReservedForAnother(circle.Id.Value, app.AppId), Is.False, $"{app.Name}: its own {circle.Name}");
                Assert.That(Reserved.IsCircleIdReservedForAnother(circle.Id.Value, Guid.NewGuid()), Is.True, $"{app.Name}: {circle.Name}");
                Assert.That(Reserved.IsPlatformCircleSlug(circle.Slug), Is.True, $"{app.Name}: {circle.Slug}");
            }
        }

        Assert.That(Reserved.IsDriveIdReservedForAnother(Guid.NewGuid(), Guid.NewGuid()), Is.False);
        Assert.That(Reserved.IsCircleIdReservedForAnother(Guid.NewGuid(), Guid.NewGuid()), Is.False);
    }

    [Test]
    public void TheRetiredPlatformCirclesAreReservedAgainstEveryApp()
    {
        var retired = V19ToV20VersionMigrationService.RetiredSystemCircleIds.Concat(V20ToV21VersionMigrationService.RetiredCircleIds);
        foreach (var id in retired)
        {
            Assert.That(Reserved.IsCircleIdReservedForAnother(id, Guid.NewGuid()), Is.True, $"{id}");
            Assert.That(Reserved.IsCircleIdReservedForAnother(id, OwnerConsoleApp.AppId), Is.True, $"{id}: the owner's too");
        }
    }

    [Test]
    public void EveryPlatformAppHasItsSlug_NoOtherAppDoes()
    {
        foreach (var app in PlatformApps.All)
        {
            Assert.That(Reserved.PlatformAppSlugOf(app.AppId), Is.EqualTo(app.AppSlug), app.Name);
        }

        Assert.That(Reserved.PlatformAppSlugOf(Guid.NewGuid()), Is.Null);
    }

    [Test]
    public void ASystemDrivesSharingModelIsItsDefinitions_NoOtherDriveHasOne()
    {
        foreach (var drive in PlatformApps.SeededDrives)
        {
            Assert.That(Reserved.SystemDriveSharingModel(drive.TargetDrive.Alias.Value), Is.EqualTo(drive.SharingModel), drive.Name);
        }

        Assert.That(Reserved.SystemDriveSharingModel(Guid.NewGuid()), Is.Null);
    }
}
