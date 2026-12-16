using System.Collections.Generic;

namespace Odin.Services.Configuration.VersionUpgrade;

/// <summary>
/// How hard an upgrade step asks to be run, so a step can wait until someone starts it without anyone being told.
/// </summary>
public enum DataUpgradeLevel
{
    /// <summary>No step is waiting.</summary>
    None = 0,

    /// <summary>
    /// Runs whenever an upgrade runs: one the owner starts (the console's run-upgrade button), or one a step that isn't
    /// optional starts.  While only optional steps wait the identity counts as up to date: no client says anything, the
    /// owner's login doesn't start an upgrade, and connecting works.
    /// </summary>
    /// <remarks>
    /// It may never run, so only a step nothing depends on is optional: no code may read what it writes without checking
    /// the version, connecting mustn't need it (as the Connect circles do, #2105), and it mustn't need the pre-passes every
    /// upgrade runs first (a new system drive, say), which wait with it.  The ladder stops at a step that fails, so an
    /// optional one that fails holds back the steps after it.
    /// </remarks>
    Optional = 1,

    /// <summary>
    /// As <see cref="Required"/> on the server and in the owner console, which sends an app sign-in to the upgrade page,
    /// but connecting doesn't wait for it, so connecting mustn't need it; an app that reads the level (X-UPGRADE-LEVEL,
    /// upgradeLevel) mentions it but doesn't insist.
    /// </summary>
    Nudge = 2,

    /// <summary>The owner's login starts it, connecting waits for it, and clients insist.</summary>
    Required = 3
}

public static class DataUpgradeLevels
{
    // The level of each step by the data version it brings an identity to.  A step not listed is Required, as every step
    // was before levels
    private static readonly IReadOnlyDictionary<int, DataUpgradeLevel> Steps = new Dictionary<int, DataUpgradeLevel>
    {
        // Feed on its grant to the channels the owner console made: until it runs, Feed's own token reaches one only
        // once the owner adds it on the console's permission page, as before
        [23] = DataUpgradeLevel.Optional,
        // The pre-installed and core apps get the keys and drive grants their definition gained: until it runs, an app reaches
        // what those open only once the owner adds them on the console's permission page
        [24] = DataUpgradeLevel.Optional,
        // Chat's circles to Contacts again, at the owner's login: those Chat's client made since the identity ran v24.  An
        // identity still at v23 runs v24 first
        [25] = DataUpgradeLevel.Nudge
    };

    /// <summary>Whether a step that isn't optional waits for an identity whose data is at <paramref name="tenantVersion"/>.</summary>
    public static bool MustRun(int tenantVersion) => MustRun(Waiting(tenantVersion));

    internal static bool MustRun(DataUpgradeLevel waiting) => waiting > DataUpgradeLevel.Optional;

    /// <summary>Whether a <see cref="DataUpgradeLevel.Required"/> step waits, which connecting waits for.</summary>
    public static bool BlocksConnecting(int tenantVersion) => BlocksConnecting(Waiting(tenantVersion));

    internal static bool BlocksConnecting(DataUpgradeLevel waiting) => waiting == DataUpgradeLevel.Required;

    /// <summary>The most a waiting step asks of an identity whose data is at <paramref name="tenantVersion"/>.</summary>
    public static DataUpgradeLevel Waiting(int tenantVersion) => Waiting(tenantVersion, Version.DataVersionNumber, Steps);

    internal static DataUpgradeLevel Waiting(int tenantVersion, int releaseVersion, IReadOnlyDictionary<int, DataUpgradeLevel> steps)
    {
        var level = DataUpgradeLevel.None;
        for (var version = tenantVersion + 1; version <= releaseVersion; version++)
        {
            var step = steps.GetValueOrDefault(version, DataUpgradeLevel.Required);
            if (step > level)
            {
                level = step;
            }
        }

        return level;
    }
}
