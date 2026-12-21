using System.Collections.Generic;

namespace Odin.Services.Configuration.VersionUpgrade;

/// <summary>
/// How much the user is told about a waiting upgrade step, and whether it blocks.  Every level runs at the owner's login.
/// </summary>
public enum DataUpgradeLevel
{
    /// <summary>No step is waiting.</summary>
    None = 0,

    /// <summary>
    /// <b>NOT AN OPTIONAL UPGRADE, despite its name: read it as "Quiet".</b>  It runs at the owner's login like any step;
    /// only the clients aren't told while it waits: no X-REQUIRES-UPGRADE, no Pending state, and connecting works.  While
    /// it runs, as at every level, requests get VersionUpgradeMiddleware's 503 (connecting too) and the version info says
    /// Running.  The name stays because "optional" is on the wire (X-UPGRADE-LEVEL, upgradeLevel).
    /// </summary>
    /// <remarks>
    /// An identity whose owner never logs in never runs it, so only a step nothing depends on is this level: no code may
    /// read what it writes without checking the version, connecting mustn't need it (as the Connect circles do, #2105), and
    /// it mustn't need the pre-passes every upgrade runs first (a new system drive, say), which wait with it.  The ladder
    /// stops at a step that fails, so one that fails holds back the steps after it; the next build's owner login tries it
    /// again, as for a Nudge step.
    /// </remarks>
    Optional = 1,

    /// <summary>
    /// The owner's login starts it, and the owner console sends an app sign-in to the upgrade page while it is pending; an
    /// app that reads the level (X-UPGRADE-LEVEL, upgradeLevel) mentions it but doesn't insist.  It blocks nothing
    /// (VersionUpgradeScheduler.IsBlockedByUpgradeAsync), so nothing that waits on that may need it, nor the pre-passes
    /// every upgrade runs first, which wait with it, and its step must bear a connection made while it runs (background
    /// work doesn't pass VersionUpgradeMiddleware); and one that failed on this build stays quiet until the next, whose
    /// owner's login tries it again.
    /// </summary>
    Nudge = 2,

    /// <summary>The owner's login starts it, it blocks (<see cref="DataUpgradeLevels.Blocks(int)"/>), and clients insist.</summary>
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
        // identity at v22 or v23 runs v23 and v24 first, v24's grants included
        [25] = DataUpgradeLevel.Nudge,
        // Filesync's drive requires payload hashes: until it runs, a payload without them is taken there, as before
        [26] = DataUpgradeLevel.Optional
    };

    /// <summary>
    /// Whether clients are told of the steps waiting for an identity whose data is at <paramref name="tenantVersion"/>: not
    /// for <see cref="DataUpgradeLevel.Optional"/> ones alone.
    /// </summary>
    public static bool IsAnnounced(int tenantVersion) => IsAnnounced(Waiting(tenantVersion));

    internal static bool IsAnnounced(DataUpgradeLevel waiting) => waiting > DataUpgradeLevel.Optional;

    /// <summary>
    /// Whether an upgrade is due for an identity whose data is at <paramref name="tenantVersion"/>: one clients are told
    /// of (<paramref name="announcedOnly"/>, <see cref="IsAnnounced(int)"/>), or any, an Optional step included, for the
    /// owner's login.
    /// </summary>
    public static bool IsDue(int tenantVersion, bool announcedOnly) =>
        IsDue(tenantVersion, announcedOnly, Version.DataVersionNumber, Steps);

    internal static bool IsDue(int tenantVersion, bool announcedOnly, int releaseVersion,
        IReadOnlyDictionary<int, DataUpgradeLevel> steps) =>
        announcedOnly ? IsAnnounced(Waiting(tenantVersion, releaseVersion, steps)) : tenantVersion < releaseVersion;

    /// <summary>
    /// Whether a step that blocks, a <see cref="DataUpgradeLevel.Required"/> one, waits: the rule behind
    /// VersionUpgradeScheduler.IsBlockedByUpgradeAsync and a failed upgrade's Failed state.
    /// </summary>
    public static bool Blocks(int tenantVersion) => Blocks(Waiting(tenantVersion));

    internal static bool Blocks(DataUpgradeLevel waiting) => waiting == DataUpgradeLevel.Required;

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
