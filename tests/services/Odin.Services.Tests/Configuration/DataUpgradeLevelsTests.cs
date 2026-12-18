using System.Collections.Generic;
using NUnit.Framework;
using Odin.Services.Configuration.VersionUpgrade;

namespace Odin.Services.Tests.Configuration;

public class DataUpgradeLevelsTests
{
    private static readonly Dictionary<int, DataUpgradeLevel> Steps = new()
    {
        [23] = DataUpgradeLevel.Optional,
        [24] = DataUpgradeLevel.Nudge,
        [25] = DataUpgradeLevel.Optional
    };

    [TestCase(25, 25, DataUpgradeLevel.None, TestName = "up to date")]
    [TestCase(24, 25, DataUpgradeLevel.Optional, TestName = "only an optional step waits")]
    [TestCase(23, 25, DataUpgradeLevel.Nudge, TestName = "a nudge waits among optional ones")]
    [TestCase(22, 23, DataUpgradeLevel.Optional, TestName = "the release's only new step is optional")]
    [TestCase(21, 25, DataUpgradeLevel.Required, TestName = "a step not listed is required, as before levels")]
    public void TheMostAWaitingStepAsks(int tenantVersion, int releaseVersion, DataUpgradeLevel expected)
    {
        Assert.That(DataUpgradeLevels.Waiting(tenantVersion, releaseVersion, Steps), Is.EqualTo(expected));
    }

    [TestCase(DataUpgradeLevel.None, false)]
    [TestCase(DataUpgradeLevel.Optional, false)]
    [TestCase(DataUpgradeLevel.Nudge, false)]
    [TestCase(DataUpgradeLevel.Required, true)]
    public void OnlyARequiredStepBlocks(DataUpgradeLevel waiting, bool blocks)
    {
        Assert.That(DataUpgradeLevels.Blocks(waiting), Is.EqualTo(blocks));
    }

    // What X-REQUIRES-UPGRADE goes by; an identity only optional steps wait for hears nothing.  Here rather than over
    // HTTP alone: UpgradeLevelHeaderTests needs a release whose newest steps are optional
    [TestCase(DataUpgradeLevel.None, false)]
    [TestCase(DataUpgradeLevel.Optional, false)]
    [TestCase(DataUpgradeLevel.Nudge, true)]
    [TestCase(DataUpgradeLevel.Required, true)]
    public void AnOptionalStepAloneIsNotAnnounced(DataUpgradeLevel waiting, bool announced)
    {
        Assert.That(DataUpgradeLevels.IsAnnounced(waiting), Is.EqualTo(announced));
    }

    // Optional isn't optional: the owner's login runs it, though no client is told.  On a step table of its own, so it
    // runs whatever the release's newest step is
    [TestCase(24, true, false, TestName = "only optional steps wait: told nothing")]
    [TestCase(24, false, true, TestName = "only optional steps wait: the owner's login runs them")]
    [TestCase(23, true, true, TestName = "a nudge waits: told")]
    [TestCase(25, false, false, TestName = "up to date: nothing runs")]
    public void TheOwnersLoginRunsWhatClientsAreNotToldOf(int tenantVersion, bool announcedOnly, bool due)
    {
        Assert.That(DataUpgradeLevels.IsDue(tenantVersion, announcedOnly, 25, Steps), Is.EqualTo(due));
    }

    [Test]
    public void NothingWaitsAtTheReleaseVersion()
    {
        Assert.That(DataUpgradeLevels.Waiting(Version.DataVersionNumber), Is.EqualTo(DataUpgradeLevel.None));
        Assert.That(DataUpgradeLevels.IsAnnounced(Version.DataVersionNumber), Is.False);
        Assert.That(DataUpgradeLevels.Blocks(Version.DataVersionNumber), Is.False);
    }
}
