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

    /// <summary>True when the owner may not modify this drive.  See <see cref="ProtectedDrives"/>.</summary>
    public static bool IsProtected(Guid driveId) => ProtectedAliases.Contains(driveId);

    private static readonly HashSet<Guid> ProtectedAliases = ProtectedDrives.Select(d => d.Alias.Value).ToHashSet();

    /// <summary>
    /// What a system drive's definition says of <see cref="StorageDrive.BlockEnumeration"/>, which is what the drive
    /// has: the owner can't change it on a system drive, and one stored before the option existed has it off.  Null for
    /// every other drive.
    /// </summary>
    public static bool? BlockEnumerationOf(TargetDrive drive) => DefinitionOf(drive)?.BlockEnumeration;

    /// <summary>A system drive's definition; null for every other drive.</summary>
    public static CreateDriveRequest? DefinitionOf(TargetDrive? drive) =>
        drive != null && ProtectedDefinitions.TryGetValue(drive, out var definition) ? definition : null;

    /// <summary>Whether the drive is unarchived and stores the settings its definition gives.</summary>
    public static bool MatchesDefinition(StorageDrive drive, CreateDriveRequest definition) =>
        !drive.IsArchived &&
        drive.Data.AllowAnonymousReads == definition.AllowAnonymousReads &&
        drive.Data.AllowSubscriptions == definition.AllowSubscriptions &&
        drive.Data.BlockEnumeration == definition.BlockEnumeration;

    //
    // Circles
    //

    /// <summary>Apps an owner could install before they were pre-installed, whose install's grants an upgrade sets to the tree's.</summary>
    public static bool InstalledBeforePreinstalled(Guid appId) => AppsInstalledBeforePreinstalled.Contains(appId);

    private static readonly HashSet<Guid> AppsInstalledBeforePreinstalled = [FilesyncApp.AppId, PhotosApp.AppId];

    // Every app's, as an install may declare an app's circles without the tree's ids; an app holds one circle per slug
    private static readonly HashSet<(Guid AppId, OdinSlug Slug)> DeclaredCircleAddresses =
        All.SelectMany(a => a.Circles.Select(c => (a.AppId, c.Slug))).ToHashSet();

    /// <summary>
    /// True when the app tree declares this circle.  Known by its id, when the tree re-applies its owner, grant rule
    /// and designation on version upgrades -- an install that declares the tree's id makes such a circle; or by its
    /// address (app and slug): an install that declares none, as Filesync's and Photos' before they were pre-installed
    /// (#2136), and the upgrades, looking circles up by id, leave such a circle as the install made it.
    /// </summary>
    /// <remarks>
    /// The distinction a client needs before offering to edit any of those: a change to a declared circle under the tree's
    /// id may be undone by an upgrade that re-applies it, while one found by its address (an install made it, any app's) is
    /// left as the install made it -- but Filesync's and Photos', whose grants are set to the tree's when the browser makes
    /// their drive again (<see cref="InstalledBeforePreinstalled"/>) -- as is an app's runtime circle -- the feed app minting one per channel, say -- owned
    /// by an app but named by nobody.  App ownership alone does not separate declared from runtime, which is the mistake
    /// this exists to stop a client making.
    /// <para>
    /// Built once: the tree is static, and this is asked per circle on a page that lists them.
    /// </para>
    /// </remarks>
    public static bool IsTreeDeclaredCircle(CircleDefinition circle) => TreeOwnerOfCircle(circle) != null;

    /// <summary>The app whose tree entry declares this circle, whatever app the stored circle now names; null for any other.</summary>
    public static Guid? TreeOwnerOfCircle(Guid circleId) => TreeCircleOwners.TryGetValue(circleId, out var appId) ? appId : null;

    /// <summary>
    /// As <see cref="TreeOwnerOfCircle(Guid)"/>, and for a circle an install made under its own id, found by its address
    /// (<see cref="IsTreeDeclaredCircle"/>), the app the address names.
    /// </summary>
    public static Guid? TreeOwnerOfCircle(CircleDefinition circle) =>
        TreeOwnerOfCircle(circle.Id.Value) ??
        (circle.AppId is { } appId && circle.Slug.HasValue && DeclaredCircleAddresses.Contains((appId, circle.Slug)) ? appId : null);

    private static readonly Dictionary<Guid, Guid> TreeCircleOwners =
        All.SelectMany(a => a.Circles.Select(c => (CircleId: c.Id.Value, a.AppId))).ToDictionary(x => x.CircleId, x => x.AppId);

    //
    // The apps
    //

    /// <summary>
    /// True when the id names an app the platform ships, whether or not it is registered here.
    /// </summary>
    /// <remarks>
    /// The exemption circle creation applies before consulting the registration table
    /// (<c>CircleDefinitionService.AssertOwningAppExistsAsync</c>): a platform app the identity has not
    /// installed may still own a circle the console makes for it.  Provisioning does not need this -- it
    /// creates its circles with validation skipped -- so the only caller is a person naming an app.
    /// </remarks>
    public static bool IsPlatformApp(Guid appId) => PlatformAppIds.Contains(appId);

    private static readonly HashSet<Guid> PlatformAppIds = All.Select(a => a.AppId).ToHashSet();

    /// <summary>
    /// True when the owner may uninstall this app the platform knows (#2138): a pre-installed app or one installed on
    /// demand.  False for the core apps, and for any id the platform doesn't know.
    /// </summary>
    public static bool IsPreinstalledOrKnown(Guid appId) => PreinstalledApps.Contains(appId) || KnownApps.Contains(appId);
}
