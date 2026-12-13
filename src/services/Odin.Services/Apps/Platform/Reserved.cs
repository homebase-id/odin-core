using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core;
using Odin.Services.Configuration.VersionUpgrade.Version19tov20;
using Odin.Services.Configuration.VersionUpgrade.Version20tov21;

namespace Odin.Services.Apps.Platform;

#nullable enable

/// <summary>
/// What the platform reserves for its own apps, installed here or not: their ids, slugs, drive ids and circle ids and
/// slugs, and which are system apps.  What code outside setup asks of the platform's apps, through these questions
/// only; the setup definitions (<see cref="PlatformApps"/>) are what it is built from, so there is one list.
/// </summary>
public static class Reserved
{
    /// <summary>The owner console and the core apps: never uninstalled or revoked.</summary>
    public static bool IsSystemApp(Guid appId) => CoreApps.Contains(appId);

    /// <summary>
    /// An app the platform ships, installed here or not: one the owner console may make a circle for before it is
    /// installed (<c>CircleDefinitionService.AssertOwningAppExistsAsync</c>).
    /// </summary>
    public static bool IsPlatformApp(Guid appId) => AppSlugs.ContainsKey(appId);

    /// <summary>A platform app the owner may uninstall and install again: a pre-installed or known one.</summary>
    public static bool IsOptionalPlatformApp(Guid appId) => PlatformApps.IsPreinstalledOrKnown(appId);

    /// <summary>The platform app <paramref name="slug"/> is reserved for when that isn't <paramref name="appId"/>, else null.</summary>
    public static (Guid AppId, string Name)? AppSlugReservedForAnother(OdinSlug slug, Guid appId) =>
        AppsBySlug.TryGetValue(slug, out var app) && app.AppId != appId ? app : null;

    /// <summary>True when <paramref name="driveId"/> is the drive of a platform app other than <paramref name="appId"/>.</summary>
    public static bool IsDriveIdReservedForAnother(Guid driveId, Guid appId) =>
        DriveOwners.TryGetValue(driveId, out var owner) && owner != appId;

    /// <summary>
    /// True when <paramref name="circleId"/> is the circle of a platform app other than <paramref name="appId"/>, or a
    /// retired platform circle's, which older registrations and upgrades may still name.
    /// </summary>
    public static bool IsCircleIdReservedForAnother(Guid circleId, Guid appId) =>
        RetiredCircleIds.Contains(circleId) || (PlatformApps.TreeOwnerOfCircle(circleId) is { } owner && owner != appId);

    /// <summary>A slug one of the platform's circles has, which a slug made for another circle avoids.</summary>
    public static bool IsPlatformCircleSlug(OdinSlug slug) => CircleSlugs.Contains(slug);

    private static readonly Dictionary<Guid, OdinSlug> AppSlugs = PlatformApps.All.ToDictionary(a => a.AppId, a => a.AppSlug);

    private static readonly Dictionary<OdinSlug, (Guid AppId, string Name)> AppsBySlug =
        PlatformApps.All.ToDictionary(a => a.AppSlug, a => (a.AppId, a.Name));

    private static readonly Dictionary<Guid, Guid> DriveOwners = PlatformApps.All
        .SelectMany(a => a.Drives.Select(d => (Id: d.TargetDrive.Alias.Value, a.AppId)))
        .DistinctBy(d => d.Id)
        .ToDictionary(d => d.Id, d => d.AppId);

    private static readonly HashSet<Guid> RetiredCircleIds =
        [..V19ToV20VersionMigrationService.RetiredSystemCircleIds, ..V20ToV21VersionMigrationService.RetiredCircleIds];

    private static readonly HashSet<OdinSlug> CircleSlugs = PlatformApps.AllCircles.Select(c => c.Slug).ToHashSet();
}
