using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core;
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
    /// An app the platform ships, installed here or not: one the owner console may make a circle for before it is
    /// installed (<c>CircleDefinitionService.AssertOwningAppExistsAsync</c>).
    /// </summary>
    public static bool IsPlatformApp(Guid appId) => AppIds.Contains(appId);

    /// <summary>A platform app the owner may uninstall and install again: a pre-installed or known one.</summary>
    public static bool IsOptionalPlatformApp(Guid appId) => PreinstalledApps.Contains(appId) || KnownApps.Contains(appId);

    /// <summary>A drive the platform makes for its system and pre-installed apps, which the owner may not modify.</summary>
    public static bool IsSystemDrive(Guid driveId) => SystemDriveIds.Contains(driveId);

    /// <summary>The platform app <paramref name="slug"/> is reserved for when that isn't <paramref name="appId"/>, else null.</summary>
    public static (Guid AppId, string Name)? AppSlugReservedForAnother(OdinSlug slug, Guid appId) =>
        AppsBySlug.TryGetValue(slug, out var app) && app.AppId != appId ? app : null;

    /// <summary>True when <paramref name="driveId"/> is the drive of a platform app other than <paramref name="appId"/>.</summary>
    public static bool IsDriveIdReservedForAnother(Guid driveId, Guid appId) =>
        DriveOwners.TryGetValue(driveId, out var owner) && owner != appId;

    /// <summary>
    /// True when <paramref name="circleId"/> is another platform app's circle, or a retired platform circle's, which
    /// older registrations and upgrades may still name.
    /// </summary>
    public static bool IsCircleIdReservedForAnother(Guid circleId, Guid appId) => WhyCircleIdIsReserved(circleId, appId) != null;

    /// <summary>Why <paramref name="circleId"/> is reserved against <paramref name="appId"/>, or null when it isn't.</summary>
    public static string? WhyCircleIdIsReserved(Guid circleId, Guid appId) =>
        RetiredCircleIds.Contains(circleId) ? "it was a platform circle's, retired, which older registrations may still name"
        : PlatformApps.TreeOwnerOfCircle(circleId) is { } owner && owner != appId ? $"it is platform app {owner}'s circle"
        : null;

    /// <summary>The slug the platform gives the circle <paramref name="circleId"/>, or null for one not the platform's.</summary>
    public static OdinSlug? PlatformCircleSlugOf(Guid circleId) => CircleSlugsById.TryGetValue(circleId, out var slug) ? slug : null;

    /// <summary>A slug one of the platform's circles has, which a slug made for another circle avoids.</summary>
    public static bool IsPlatformCircleSlug(OdinSlug slug) => CircleSlugs.Contains(slug);

    private static readonly HashSet<Guid> AppIds = PlatformApps.All.Select(a => a.AppId).ToHashSet();

    private static readonly HashSet<Guid> SystemDriveIds = PlatformApps.ProtectedDrives.Select(d => d.Alias.Value).ToHashSet();

    private static readonly Dictionary<OdinSlug, (Guid AppId, string Name)> AppsBySlug =
        PlatformApps.All.ToDictionary(a => a.AppSlug, a => (a.AppId, a.Name));

    private static readonly Dictionary<Guid, Guid> DriveOwners = PlatformApps.All
        .SelectMany(a => a.Drives.Select(d => (Id: d.TargetDrive.Alias.Value, a.AppId)))
        .ToDictionary(d => d.Id, d => d.AppId);

    private static readonly HashSet<Guid> RetiredCircleIds =
        [..V19ToV20VersionMigrationService.RetiredSystemCircleIds, ..V20ToV21VersionMigrationService.RetiredCircleIds];

    private static readonly HashSet<OdinSlug> CircleSlugs = PlatformApps.AllCircles.Select(c => c.Slug).ToHashSet();

    private static readonly Dictionary<Guid, OdinSlug> CircleSlugsById = PlatformApps.AllCircles.ToDictionary(c => c.Id.Value, c => c.Slug);
}
