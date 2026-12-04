using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Membership.Circles;

namespace Odin.Services.Apps.Platform;

/// <summary>Social Sync.  A known app, installed on demand; its install registers it.</summary>
public static class SocialSyncApp
{
    public static readonly Guid AppId = Guid.Parse("99bbae1f-4c99-4944-aecd-0356bfe8974e");

    public static readonly CircleDefinition SocialSyncCircle = new()
    {
        Id = Guid.Parse("94978395c00247cd8c5f32eb4ca61a06"),
        Name = "SocialSync",
        Slug = (OdinSlug)"socialsync",
        Description = "Members of your social sync",
        Emoji = "🔄",
        AppId = AppId,
        GrantOn = CircleGrantOn.None,
        Designation = CircleDesignation.Personal,
        DriveGrants = [],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Social Sync", (OdinSlug)"social-sync",
        Drives: [],
        Circles: [SocialSyncCircle],
        Grants: [],
        Permissions: new PermissionSet());
}
