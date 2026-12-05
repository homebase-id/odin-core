using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core;
using Odin.Services.Authorization.Permissions;

namespace Odin.Services.Apps.Builtin;

/// <summary>
/// Apps the platform knows about that an identity does not start with: they own drives and circles, which arrive only
/// when the owner installs the app.  The owner may uninstall each, as any app that isn't one of the
/// <see cref="CoreApps"/>.
/// </summary>
public static class KnownApps
{
    public static readonly IReadOnlyList<WellknownAppDefinition> Apps =
    [
        new(SystemAppConstants.CommunityAppId, "Community", (OdinSlug)"community",
            Drives: [BuiltinDrives.CommunityDrive],
            Circles: [BuiltinCircles.CommunityCircle],
            Permissions: new PermissionSet()),

        new(SystemAppConstants.SocialSyncAppId, "Social Sync", (OdinSlug)"social-sync",
            Drives: [],
            Circles: [BuiltinCircles.SocialSyncCircle],
            Permissions: new PermissionSet()),

        // BuiltinDrives.ListsDrive is given to every identity though its app has no entry, because Chat's circle-member
        // grant names it and issuing a grant for an absent drive throws (BuiltinProvisioner.CarryOverDrives).
        //
        // new(SystemAppConstants.ListsAppId, "Lists", (OdinSlug)"lists",
        //     Drives: [BuiltinDrives.ListsDrive],
        //     Circles: [BuiltinCircles.ListsCircle],
        //     Permissions: new PermissionSet()),
    ];

    public static bool Contains(Guid appId) => AppIds.Contains(appId);

    private static readonly HashSet<Guid> AppIds = Apps.Select(a => a.AppId).ToHashSet();
}
