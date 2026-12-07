using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;

namespace Odin.Services.Apps.Platform;

/// <summary>Community: an identity's communities.  A known app, installed on demand; its install registers it.</summary>
public static class CommunityApp
{
    // The ids first: other apps' definitions read them while this one may still be being made

    /// <summary>
    /// The id the community client registers with (odin-js, common-app/src/constants.ts <c>COMMUNITY_APP_ID</c>).
    /// </summary>
    public static readonly Guid AppId = Guid.Parse("77ed6136-6b33-4654-8088-3d89c91e6065");

    /// <summary>The Community app's drive.  DO NOT CHANGE ITS ALIAS OR TYPE.</summary>
    public static readonly TargetDrive CommunityDrive = new()
    {
        Alias = Guid.Parse("3e5de26f8fa343c1975ad0dd2aa8564c"),
        Type = Guid.Parse("93a6e08d14d9479e8d99bae4e5348a16")
    };

    public static readonly CircleDefinition CommunityCircle = new()
    {
        Id = Guid.Parse("678306e834d0484ab7aabbb98e5c65b2"),
        Name = "Community",
        Slug = (OdinSlug)"community",
        Description = "Members of your community",
        Emoji = "🏘️",
        AppId = AppId,
        GrantOn = CircleGrantOn.OwnFlowConnect,
        Designation = CircleDesignation.Personal,
        DriveGrants = [],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Community", (OdinSlug)"community",
        Drives:
        [
            new CreateDriveRequest
            {
                Name = "Community", TargetDrive = CommunityDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"community", DriveTypeSlug = (OdinSlug)"community",
                AllowAnonymousReads = false, OwnerOnly = false
            }
        ],
        Circles: [CommunityCircle],
        Grants: [],
        Permissions: new PermissionSet());
}
