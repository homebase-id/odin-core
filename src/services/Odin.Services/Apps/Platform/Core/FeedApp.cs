using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>Feed: the identity's feed and its channels.  A core app.</summary>
public static class FeedApp
{
    // The ids first: other apps' definitions read them while this one may still be being made
    public static readonly Guid AppId = Guid.Parse("5f887d80-0132-4294-ba40-bda79155551d");

    /// <summary>
    /// One of the feed app's drives: its channels and the Feed drive.  A feed channel is a drive the feed app owns, not a
    /// drive of a type: the type is the app's own vocabulary, which any app or peer can put on a drive.  The Feed drive is
    /// owner-only, so no follower can read or follow it.
    /// </summary>
    public static bool OwnsDrive(StorageDrive drive) => drive.AppId == AppId;

    // DO NOT CHANGE A DRIVE'S ALIAS OR TYPE: the drive exists on identities, and its alias is its storage id.
    public static readonly TargetDrive FeedDrive = new()
    {
        Alias = Guid.Parse("4db49422ebad02e99ab96e9c477d1e08"),
        Type = Guid.Parse("a3227ffba87608beeb24fee9b70d92a6")
    };

    public static readonly TargetDrive PublicPostsChannelDrive = new()
    {
        Alias = Guid.Parse("e8475dc46cb4b6651c2d0dbd0f3aad5f"),
        Type = SystemDriveConstants.ChannelDriveType
    };

    public static readonly OdinSlug ChannelDriveTypeSlug = new("channel");

    // Read on every other channel drive the Feed app owns, but an owner-only or zero-knowledge one, is added as each is
    // made, the ones before by the v21 -> v22 upgrade (FeedCircleChannelReadGrants).
    public static readonly CircleDefinition FeedCircle = new()
    {
        Id = Guid.Parse("cb29850cd326480b9c91deb0fbf061d7"),
        Name = "Feed",
        Slug = (OdinSlug)"feed",
        Description = "Members can post to your feed",
        Emoji = "📣",
        AppId = AppId,
        GrantOn = CircleGrantOn.None,
        Designation = CircleDesignation.Personal,
        DriveGrants =
        [
            CircleGrant(FeedDrive, WriteReact),
            CircleGrant(PublicPostsChannelDrive, DrivePermission.Read)
        ],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Feed", (OdinSlug)"feed",
        Drives:
        [
            new CreateDriveRequest
            {
                Name = "Feed", TargetDrive = FeedDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"feed", DriveTypeSlug = (OdinSlug)"feed",
                AllowAnonymousReads = false, OwnerOnly = true
            },
            new CreateDriveRequest
            {
                Name = "Public Posts", TargetDrive = PublicPostsChannelDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"posts", DriveTypeSlug = ChannelDriveTypeSlug,
                AllowAnonymousReads = true, OwnerOnly = false, AllowSubscriptions = true,
                // The only drive seeded CDN-on: public posts and their media are what the CDN exists to serve,
                // and CdnAuthPathHandler fails outright when no drive is enabled.
                AllowCdn = true
            }
        ],
        Circles: [FeedCircle],
        Grants:
        [
            Grant(ChatApp.StickerDrive, DrivePermission.ReadWrite),
            Grant(FeedDrive, DrivePermission.ReadWrite),
            Grant(ContactsApp.ProfileDrive, DrivePermission.Read),
            Grant(HomePageApp.HomePageConfigDrive, DrivePermission.Read),
            // Read only: contact writes go through ContactService, which keeps the per-app data a direct drive write
            // would wipe (#1614).
            Grant(ContactsApp.ContactDrive, DrivePermission.Read),
            Grant(PublicPostsChannelDrive, DrivePermission.ReadWrite)
        ],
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
            PermissionKeys.SendPushNotifications))
    {
        RegisteredName = "Homebase - Feed",
        // Registered with no circle-member grant at all, not an empty one
        CircleMemberGrants = null
    };
}
