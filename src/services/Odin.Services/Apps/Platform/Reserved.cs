using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Services.Configuration.VersionUpgrade.Version19tov20;
using Odin.Services.Configuration.VersionUpgrade.Version20tov21;

namespace Odin.Services.Apps.Platform;

#nullable enable

/// <summary>
/// What the platform reserves for its apps, installed here or not: what code outside setup asks of them.  Built from the
/// setup definitions (<see cref="PlatformApps"/>), so there is one list.
/// </summary>
public static class Reserved
{
    /// <summary>The owner console and the core apps: never uninstalled or revoked.</summary>
    public static bool IsSystemApp(Guid appId) => CoreApps.Contains(appId);

    /// <summary>
    /// The drive grants a pre-installed or core app's definition declares, for it to restore on the drives it owns
    /// (<c>AppDriveService.RestoreGrantsAsync</c>); none for any other app.
    /// </summary>
    public static IReadOnlyList<Authorization.ExchangeGrants.PermissionedDrive> DeclaredGrants(Guid appId) =>
        PlatformApps.Provisioned.SingleOrDefault(a => a.AppId == appId)?.Grants ?? [];

    /// <summary>
    /// An app the platform ships, installed here or not: one the owner console may make a circle for before it is
    /// installed (<c>CircleDefinitionService.AssertOwningAppExistsAsync</c>).
    /// </summary>
    public static bool IsPlatformApp(Guid appId) => AppSlugsById.ContainsKey(appId);

    /// <summary>A platform app the owner may uninstall and install again: a pre-installed or known one.</summary>
    public static bool IsOptionalPlatformApp(Guid appId) => PreinstalledApps.Contains(appId) || KnownApps.Contains(appId);

    /// <summary>A drive the platform makes for its system and pre-installed apps, which the owner may not modify.</summary>
    public static bool IsSystemDrive(Guid driveId) => SystemDriveSharingModels.ContainsKey(driveId);

    /// <summary>
    /// A core app's drive: what it is, the server's definition decides, and no request (#2418).  The server makes it at
    /// setup, or has the owner's browser make one defined zero knowledge (Chat's, Private).  So neither an install nor
    /// the setup call's drives list creates one (<c>DriveManager.AssertNotAMissingCoreAppDrive</c>), and an older Chat
    /// build signing in before the browser made the Chat drive can't create it Server Share; the owner's create-drive
    /// route, which the browser makes it with, makes it as defined and takes only the keys from the request
    /// (<c>DriveManager.AsDefinedIfCoreAppDrive</c>); and it is never converted by <c>ZkDriveConversionService</c>.  A
    /// narrower set than <see cref="IsSystemDrive"/>, which also holds the pre-installed apps' drives: those are what
    /// their app's request says.
    /// </summary>
    public static bool IsCoreAppDrive(Guid driveId) => DriveOwners.TryGetValue(driveId, out var owner) && CoreApps.Contains(owner);

    /// <summary>
    /// A core app's drive as the server defines it, with <paramref name="zkKeys"/> for its keys: the owner's browser's,
    /// for one defined zero knowledge.  Only for a drive <see cref="IsCoreAppDrive"/> names.
    /// </summary>
    public static CreateDriveRequest CoreAppDriveAsDefined(Guid driveId, ZkConvertDriveRequest? zkKeys) =>
        PlatformApps.SeededDrives.First(d => d.TargetDrive.Alias.Value == driveId).WithZkKeys(zkKeys!);

    /// <summary>The platform app <paramref name="slug"/> is reserved for when that isn't <paramref name="appId"/>, else null.</summary>
    public static (Guid AppId, string Name)? AppSlugReservedForAnother(OdinSlug slug, Guid appId) =>
        AppsBySlug.TryGetValue(slug, out var app) && app.AppId != appId ? app : null;

    /// <summary>True when <paramref name="driveId"/> is the drive of a platform app other than <paramref name="appId"/>.</summary>
    public static bool IsDriveIdReservedForAnother(Guid driveId, Guid appId) =>
        DriveOwners.TryGetValue(driveId, out var owner) && owner != appId;

    /// <summary>Whether the platform's tree gives <paramref name="driveId"/> to an app: a system drive or another app's definition drive.</summary>
    public static bool IsPlatformDrive(Guid driveId) => DriveOwners.ContainsKey(driveId);

    /// <summary>The slug the platform gives the app <paramref name="appId"/>, or null for an app not the platform's.</summary>
    public static OdinSlug? PlatformAppSlugOf(Guid appId) => AppSlugsById.TryGetValue(appId, out var slug) ? slug : null;

    /// <summary>
    /// The sharing model a system drive's definition gives it, or null for any other drive.  A zero-knowledge one is made by
    /// the owner's browser at a password login; any other at setup, and the server keeps its key.
    /// </summary>
    public static DriveSharingModel? SystemDriveSharingModel(Guid driveId) =>
        SystemDriveSharingModels.TryGetValue(driveId, out var model) ? model : null;

    //
    // Circles
    //

    /// <summary>
    /// True when <paramref name="circleId"/> is another platform app's circle, or a retired platform circle's, which
    /// older registrations and upgrades may still name.
    /// </summary>
    public static bool IsCircleIdReservedForAnother(Guid circleId, Guid appId) => WhyCircleIdIsReserved(circleId, appId) != null;

    /// <summary>Why <paramref name="circleId"/> is reserved against <paramref name="appId"/>, or null when it isn't.</summary>
    public static string? WhyCircleIdIsReserved(Guid circleId, Guid appId) =>
        RetiredCircleIds.Contains(circleId) ? "it was a platform circle's, retired, which older registrations may still name"
        : TreeOwnerOfCircle(circleId) is { } owner && owner != appId ? $"it is platform app {owner}'s circle"
        : null;

    /// <summary>The slug the platform gives the circle <paramref name="circleId"/>, or null for one not the platform's.</summary>
    public static OdinSlug? PlatformCircleSlugOf(Guid circleId) => PlatformCircles.TryGetValue(circleId, out var circle) ? circle.Slug : null;

    /// <summary>A slug one of the platform's circles has, which a slug made for another circle avoids.</summary>
    public static bool IsPlatformCircleSlug(OdinSlug slug) => CircleSlugs.Contains(slug);

    /// <summary>
    /// True when the app tree declares this circle: known by its id (an install that declares the tree's id makes such a
    /// circle), or by its address (app and slug), as an install that declares no id, like Filesync's and Photos' before
    /// they were pre-installed (#2136).
    /// </summary>
    /// <remarks>
    /// Some earlier version upgrades (v13 -&gt; v14, v17 -&gt; v18) re-applied a declared circle's owner, grant rule and
    /// designation; nothing does now, so an edit stays -- but Filesync's and Photos' grants, set to the tree's when the
    /// browser makes their drive again (<see cref="PlatformApps.InstalledBeforePreinstalled"/>).  App ownership alone does not tell a
    /// declared circle from a runtime one (the feed app mints one per channel), and who may delete a declared circle
    /// depends on it (<c>CircleDefinitionService.AssertDeletableAsync</c>).
    /// <para>
    /// Built once: the tree is static, and this is asked per circle on a page that lists them.
    /// </para>
    /// </remarks>
    public static bool IsTreeDeclaredCircle(CircleDefinition circle) => TreeOwnerOfCircle(circle) != null;

    /// <summary>The app whose tree entry declares this circle, whatever app the stored circle now names; null for any other.</summary>
    public static Guid? TreeOwnerOfCircle(Guid circleId) => PlatformCircles.TryGetValue(circleId, out var circle) ? circle.AppId : null;

    /// <summary>
    /// As <see cref="TreeOwnerOfCircle(Guid)"/>, and for a circle an install made under its own id, found by its address
    /// (<see cref="IsTreeDeclaredCircle"/>), the app the address names.
    /// </summary>
    public static Guid? TreeOwnerOfCircle(CircleDefinition circle) =>
        TreeOwnerOfCircle(circle.Id.Value) ??
        (circle.AppId is { } appId && circle.Slug.HasValue && DeclaredCircleAddresses.Contains((appId, circle.Slug)) ? appId : null);

    /// <summary>True when the platform declares this circle for the app it now names: that app's own, to change and delete.</summary>
    public static bool IsDeclaredForItsApp(CircleDefinition circle) => TreeOwnerOfCircle(circle) is { } owner && owner == circle.AppId;

    /// <summary>True when the owner may delete this circle, members aside: any but a system app's declared one, which that app depends on.</summary>
    public static bool OwnerMayDeleteCircle(CircleDefinition circle) =>
        TreeOwnerOfCircle(circle) is not { } owner || IsOptionalPlatformApp(owner);

    private static readonly Dictionary<Guid, DriveSharingModel> SystemDriveSharingModels =
        PlatformApps.SeededDrives.DistinctBy(d => d.TargetDrive.Alias.Value).ToDictionary(d => d.TargetDrive.Alias.Value, d => d.SharingModel);

    // Throws while the type is made when the tree names an app twice, or gives one no valid slug: past this, a slug is
    // written to rows other identities resolve against
    private static readonly Dictionary<Guid, OdinSlug> AppSlugsById = BuildAppSlugs();

    private static Dictionary<Guid, OdinSlug> BuildAppSlugs()
    {
        var slugs = new Dictionary<Guid, OdinSlug>();
        foreach (var app in PlatformApps.All)
        {
            if (!app.AppSlug.HasValue)
            {
                throw new OdinSystemException($"App tree entry '{app.Name}' has no valid slug");
            }

            if (!slugs.TryAdd(app.AppId, app.AppSlug))
            {
                throw new OdinSystemException($"App tree names {app.AppId} twice: '{slugs[app.AppId]}' and '{app.AppSlug}'");
            }
        }

        return slugs;
    }

    private static readonly Dictionary<OdinSlug, (Guid AppId, string Name)> AppsBySlug =
        PlatformApps.All.ToDictionary(a => a.AppSlug, a => (a.AppId, a.Name));

    private static readonly Dictionary<Guid, Guid> DriveOwners = PlatformApps.All
        .SelectMany(a => a.Drives.Select(d => (Id: d.TargetDrive.Alias.Value, a.AppId)))
        .ToDictionary(d => d.Id, d => d.AppId);

    private static readonly HashSet<Guid> RetiredCircleIds =
        [..V19ToV20VersionMigrationService.RetiredSystemCircleIds, ..V20ToV21VersionMigrationService.RetiredCircleIds];

    // Each platform circle by id: the app whose tree entry declares it, and its slug
    private static readonly Dictionary<Guid, (Guid AppId, OdinSlug Slug)> PlatformCircles = PlatformApps.All
        .SelectMany(a => a.Circles.Select(c => (c.Id.Value, Circle: (a.AppId, c.Slug))))
        .ToDictionary(x => x.Value, x => x.Circle);

    // Every app's, as an install may declare an app's circles without the tree's ids; an app holds one circle per slug
    private static readonly HashSet<(Guid AppId, OdinSlug Slug)> DeclaredCircleAddresses = PlatformCircles.Values.ToHashSet();

    private static readonly HashSet<OdinSlug> CircleSlugs = PlatformCircles.Values.Select(c => c.Slug).ToHashSet();
}
