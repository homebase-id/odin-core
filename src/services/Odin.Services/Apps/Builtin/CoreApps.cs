using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core;
using Odin.Services.Authorization.Permissions;

namespace Odin.Services.Apps.Builtin;

/// <summary>
/// The core of the platform: every identity has these apps, and the owner can neither uninstall nor revoke one (#2138);
/// one revoked before that may be restored.  With the owner console, which is not an app on this list but is core all
/// the same.
/// </summary>
/// <remarks>
/// The optional apps every identity starts with are <see cref="PreinstalledApps"/>; the apps installed on demand are
/// <see cref="KnownApps"/>.  An app is on exactly one of the three lists, and the list decides what the owner may do.
/// </remarks>
public static class CoreApps
{
    public static readonly IReadOnlyList<WellknownAppDefinition> Apps =
    [
        new(SystemAppConstants.ChatAppId, "Chat", (OdinSlug)"chat",
            Drives:
            [
                BuiltinDrives.ChatDrive,
                BuiltinDrives.StickerDrive,
                BuiltinDrives.ListsDrive
            ],
            Circles: [BuiltinCircles.ChatCircle],
            Permissions: new PermissionSet(
                PermissionKeys.ReadConnections,
                PermissionKeys.SendPushNotifications,
                PermissionKeys.ReadConnectionRequests,
                PermissionKeys.SendIntroductions,
                PermissionKeys.UseTransitRead,
                PermissionKeys.UseTransitWrite,
                PermissionKeys.ManageContacts,
                PermissionKeys.ManageProfile,
                PermissionKeys.ReadCircleMembership,
                // Kept for Chat alone: see SystemAppConstants.ChatAppRegistrationRequest.
                PermissionKeys.ManageCircleMembership)),

        new(SystemAppConstants.ContactsAppId, "Contacts", (OdinSlug)"contacts",
            Drives:
            [
                BuiltinDrives.ContactDrive,
                BuiltinDrives.ProfileDrive
            ],
            Circles: [BuiltinCircles.FriendsCircle],
            Permissions: new PermissionSet()),

        new(SystemAppConstants.FeedAppId, "Feed", (OdinSlug)"feed",
            Drives:
            [
                BuiltinDrives.FeedDrive,
                BuiltinDrives.PublicPostsChannelDrive
            ],
            Circles: [BuiltinCircles.FeedCircle],
            Permissions: new PermissionSet(
                PermissionKeys.ReadConnections,
                PermissionKeys.ReadConnectionRequests,
                PermissionKeys.ReadCircleMembership,
                PermissionKeys.ReadWhoIFollow,
                PermissionKeys.ReadMyFollowers,
                PermissionKeys.ManageFeed,
                PermissionKeys.UseTransitWrite,
                PermissionKeys.UseTransitRead,
                PermissionKeys.PublishStaticContent,
                PermissionKeys.SendPushNotifications)),

        new(SystemAppConstants.HomePageAppId, "HomePage", (OdinSlug)"homepage",
            Drives: [BuiltinDrives.HomePageConfigDrive],
            Circles: [BuiltinCircles.HomePageCircle],
            Permissions: new PermissionSet()),

        new(SystemAppConstants.RecoveryAppId, "Recovery", (OdinSlug)"recovery",
            Drives: [BuiltinDrives.ShardRecoveryDrive],
            Circles: [BuiltinCircles.RecoveryCircle],
            Permissions: new PermissionSet()),

        // Owns the transient drive.
        new(SystemAppConstants.SystemAppId, "System", (OdinSlug)"system",
            Drives: [BuiltinDrives.TransientTempDrive],
            Circles: [],
            Permissions: new PermissionSet()),
    ];

    /// <summary>True for the owner console and every app on <see cref="Apps"/>: never uninstalled or revoked.</summary>
    public static bool Contains(Guid appId) => SystemAppConstants.IsOwnerConsole(appId) || AppIds.Contains(appId);

    private static readonly HashSet<Guid> AppIds = Apps.Select(a => a.AppId).ToHashSet();
}
