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
    /// Runs only when started (the owner console's run-upgrade button), or with the next step that isn't optional.  The
    /// identity counts as up to date: no client says anything, the owner's login doesn't start it, and connecting works.
    /// </summary>
    /// <remarks>
    /// It may never run, so only a step nothing depends on is optional: no code may read what it writes without
    /// checking the version, and connecting mustn't need it (as the Connect circles do, #2105).
    /// </remarks>
    Optional = 1,

    /// <summary>As <see cref="Required"/> on the server; clients mention it but don't insist.</summary>
    Nudge = 2,

    /// <summary>The owner's login starts it, connecting waits for it, and clients insist.</summary>
    Required = 3
}

public static class DataUpgradeLevels
{
    // The level of each step by the data version it brings an identity to.  A step not listed is Required, as every step
    // was before levels
    private static readonly IReadOnlyDictionary<int, DataUpgradeLevel> Steps = new Dictionary<int, DataUpgradeLevel>();

    /// <summary>Whether a step that isn't optional waits for an identity whose data is at <paramref name="tenantVersion"/>.</summary>
    public static bool MustRun(int tenantVersion) => Waiting(tenantVersion) > DataUpgradeLevel.Optional;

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
