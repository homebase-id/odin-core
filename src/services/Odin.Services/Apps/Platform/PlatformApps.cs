using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;

namespace Odin.Services.Apps.Platform;

#nullable enable

/// <summary>
/// What the app lists say together: <see cref="CoreApps"/>, which the owner can never uninstall;
/// <see cref="PreinstalledApps"/>, which every identity starts with and the owner may uninstall; and
/// <see cref="KnownApps"/>, installed on demand.  Projections only: every fact here is worked out from the lists, never
/// kept by hand.
/// </summary>
public static class PlatformApps
{
    /// <summary>
    /// The apps an identity is configured with, core and pre-installed: registered, their drives created, their
    /// circles provisioned.  <see cref="Provisioner"/> walks exactly this list.
    /// </summary>
    public static readonly IReadOnlyList<AppDefinition> Provisioned = [..CoreApps.Apps, ..PreinstalledApps.Apps];

    /// <summary>Every app we know about: core, pre-installed and installed on demand.</summary>
    public static readonly IReadOnlyList<AppDefinition> All = [..Provisioned, ..KnownApps.Apps];

    /// <summary>The app with this id, on any list; null for any other.</summary>
    public static AppDefinition? Find(Guid appId) => All.FirstOrDefault(a => a.AppId == appId);

    /// <summary>Drives a new identity is configured with.</summary>
    public static IEnumerable<CreateDriveRequest> SeededDrives => Provisioned.SelectMany(a => a.Drives);

    /// <summary>Circles a new identity is configured with.</summary>
    public static IEnumerable<CircleDefinition> SeededCircles => Provisioned.SelectMany(a => a.Circles);

    /// <summary>
    /// The seeded drives defined Private or SelectiveShare (Vault, Email, Filesync, Photos, Location): setup never creates one, since the server would make
    /// its key; the owner's browser creates it at a password login (docs/zero-knowledge-drive-api-plan.md, 4.7).
    /// </summary>
    public static IEnumerable<CreateDriveRequest> BrowserMadeDrives => SeededDrives.Where(d => d.SharingModel.IsZeroKnowledgeDrive());

    /// <summary>What a new identity has before its owner's first password login: everything seeded but those drives.</summary>
    public static IEnumerable<CreateDriveRequest> DrivesMadeAtSetup => SeededDrives.Where(d => !d.SharingModel.IsZeroKnowledgeDrive());

    public static IEnumerable<Guid> ProvisionedAppIds => Provisioned.Select(a => a.AppId);

    /// <summary>Every drive any app owns, whether or not it is seeded.</summary>
    public static IEnumerable<CreateDriveRequest> AllDrives => All.SelectMany(a => a.Drives);

    /// <summary>The definition of a drive an app on the lists owns.</summary>
    public static CreateDriveRequest DriveDefinition(TargetDrive drive) => AllDrives.Single(d => d.TargetDrive == drive);

    /// <summary>Every circle any app owns, whether or not it is seeded.</summary>
    public static IEnumerable<CircleDefinition> AllCircles => All.SelectMany(a => a.Circles);

    //
    // Protected drives
    //

    /// <summary>
    /// Drives the owner may not rename, re-mode, archive or delete: every drive of a core or pre-installed app.
    /// <c>DriveManager</c> refuses those operations for anything in here, and it is what the owner console shows as a
    /// system drive.  Uninstalling the app that owns one, when the owner may uninstall it, is the one way it goes (#2138).
    /// </summary>
    /// <remarks>
    /// Protected is the same set as provisioned, by construction: a drive the system creates and the owner can archive is
    /// a trap.  A retired app's drive (Mail's, the old Photo app's) is on neither, and is the owner's to delete.
    /// </remarks>
    public static readonly IReadOnlyList<TargetDrive> ProtectedDrives = SeededDrives.Select(d => d.TargetDrive).ToList();

    private static readonly Dictionary<TargetDrive, CreateDriveRequest> ProtectedDefinitions =
        SeededDrives.DistinctBy(d => d.TargetDrive).ToDictionary(d => d.TargetDrive);

    /// <summary>A system drive's definition; null for every other drive.</summary>
    public static CreateDriveRequest? DefinitionOf(TargetDrive? drive) =>
        drive != null && ProtectedDefinitions.TryGetValue(drive, out var definition) ? definition : null;

    /// <summary>Whether the drive is unarchived and stores the settings its definition gives.</summary>
    public static bool MatchesDefinition(StorageDrive drive, CreateDriveRequest definition) =>
        !drive.IsArchived &&
        drive.AllowAnonymousReads == definition.AllowAnonymousReads &&
        drive.AllowSubscriptions == definition.AllowSubscriptions &&
        drive.BlockEnumeration == definition.BlockEnumeration;

    //
    // Circles
    //

    /// <summary>Apps an owner could install before they were pre-installed, whose install's grants an upgrade sets to the tree's.</summary>
    public static bool InstalledBeforePreinstalled(Guid appId) => AppsInstalledBeforePreinstalled.Contains(appId);

    private static readonly HashSet<Guid> AppsInstalledBeforePreinstalled = [FilesyncApp.AppId, PhotosApp.AppId];
}
