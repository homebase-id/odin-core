using NUnit.Framework;
using Odin.Core.Serialization;
using Odin.Services.Apps.Platform;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;

namespace Odin.Services.Tests.Drives;

/// <summary>
/// BlockEnumeration is opt-in to restrict: absent means listable, so every drive stored before the flag existed keeps
/// its behaviour.  Every drive has what it stores, a system drive too.
/// </summary>
[TestFixture]
public class BlockEnumerationTests
{
    [Test]
    public void ADriveStoredBeforeTheFlagExistedCanBeListed()
    {
        const string legacyJson = """
            {"Metadata":"","OwnerOnly":false,"IsReadonly":false,
             "AllowAnonymousReads":true,"AllowSubscriptions":false,"AllowCdn":false,"IsArchived":false}
            """;

        var details = OdinSystemSerializer.Deserialize<StorageDriveDetails>(legacyJson);

        Assert.That(details, Is.Not.Null);
        Assert.That(details!.BlockEnumeration, Is.False);
    }

    [TestCase(false, true)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    [TestCase(true, false)]
    public void ADriveHasWhatItStores(bool stored, bool webDrops)
    {
        // WebDrop's system drive too: its definition says true, which is not read here
        var drive = new StorageDrive(null!, new StorageDriveData
        {
            TargetDriveInfo = webDrops ? WebDropApp.WebDropDrive : TargetDrive.NewTargetDrive(),
            BlockEnumeration = stored
        });
        Assert.That(drive.BlockEnumeration, Is.EqualTo(stored));
    }
}
