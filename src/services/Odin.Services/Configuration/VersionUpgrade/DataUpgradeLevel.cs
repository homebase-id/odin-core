using System.Collections.Generic;

namespace Odin.Services.Configuration.VersionUpgrade;

/// <summary>
/// How much the user is told about a waiting upgrade step.  Every level runs at the owner's login; they differ in what the
/// apps say and in whether the step blocks.
/// </summary>
public enum DataUpgradeLevel
{
    /// <summary>No step is waiting.</summary>
    None = 0,

    /// <summary>
    /// <b>NOT AN OPTIONAL UPGRADE, despite its name: read it as "Quiet".</b>  The step always runs, as soon as it can: the
    /// owner's login starts it, as it starts any other step, and so does the console's run-upgrade button.  Only the
    /// telling is left out: while only these steps wait the identity counts as up to date, so no app says anything, the
    /// owner console sends no app sign-in to the upgrade page, X-REQUIRES-UPGRADE isn't sent, and connecting works.  While
    /// it runs, as for any step, requests get VersionUpgradeMiddleware's 503 and the version info says running.
    /// </summary>
    /// <remarks>
    /// The name stays because it is on the wire (X-UPGRADE-LEVEL and the version info's upgradeLevel say "optional"), and
    /// clients read it.  An identity whose owner never logs in to the console never runs it, so only a step nothing
    /// depends on is this level: no code may read what it writes without checking the version, connecting mustn't need it
    /// (as the Connect circles do, #2105), and it mustn't need the pre-passes every upgrade runs first (a new system drive,
    /// say), which wait with it.  The ladder stops at a step that fails, so one that fails holds back the steps after it;
    /// one that failed on this build is tried again on the next build's owner login, as a Nudge step is.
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
        [25] = DataUpgradeLevel.Nudge
    };

    /// <summary>
    /// Whether clients are told of the waiting steps for an identity whose data is at <paramref name="tenantVersion"/>:
    /// X-REQUIRES-UPGRADE, the version info's requiresUpgrade and its Pending state.  Not for an
    /// <see cref="DataUpgradeLevel.Optional"/> step alone, which runs all the same (<see cref="RunsAtOwnerLogin"/>).
    /// </summary>
    public static bool IsAnnounced(int tenantVersion) => IsAnnounced(Waiting(tenantVersion));

    internal static bool IsAnnounced(DataUpgradeLevel waiting) => waiting > DataUpgradeLevel.Optional;

    /// <summary>Whether the owner's login starts an upgrade: when any step waits, an Optional one too.</summary>
    internal static bool RunsAtOwnerLogin(DataUpgradeLevel waiting) => waiting > DataUpgradeLevel.None;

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
