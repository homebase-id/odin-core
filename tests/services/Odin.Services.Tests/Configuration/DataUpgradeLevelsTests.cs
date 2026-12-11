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

    [Test]
    public void TodaysStepsAreAllRequired()
    {
        Assert.That(DataUpgradeLevels.Waiting(Version.DataVersionNumber - 1), Is.EqualTo(DataUpgradeLevel.Required));
        Assert.That(DataUpgradeLevels.Waiting(Version.DataVersionNumber), Is.EqualTo(DataUpgradeLevel.None));
    }
}
