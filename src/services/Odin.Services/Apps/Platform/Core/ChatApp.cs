using System;
using System.Collections.Generic;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>
/// Chat: messaging, stickers and lists.  A core app: every identity always has messaging (docs/platform-apps-plan.md,
/// decision 5).
/// </summary>
public static class ChatApp
{
    // The ids first: other apps' definitions read them while this one may still be being made
    public static readonly Guid AppId = Guid.Parse("2d781401-3804-4b57-b4aa-d8e4e2ef39f4");

    // DO NOT CHANGE A DRIVE'S ALIAS OR TYPE: the drive exists on identities, and its alias is its storage id.  Mirrored by
    // chat-kmp homebase-common/.../config/AppConfig.kt; change one, change both.
    public static readonly TargetDrive ChatDrive = new()
    {
        Alias = Guid.Parse("9ff813aff2d61e2f9b9db189e72d1a11"),
        Type = Guid.Parse("66ea8355ae4155c39b5a719166b510e3")
    };

    public static readonly TargetDrive StickerDrive = new()
    {
        Alias = Guid.Parse("3b9c5f2e-7a41-4d6b-9e0c-8f1a2b3c4d5e"),
        Type = Guid.Parse("a8c64b10-7434-494b-8b8c-a2284bd643c8")
    };

    /// <summary>Chat's since v22: the Lists app it was made for never shipped (docs/platform-apps-plan.md, decision 2).</summary>
    public static readonly TargetDrive ListsDrive = new()
    {
        Alias = Guid.Parse("a44e7a2651f44a26ad125d7627b35d0e"),
        Type = Guid.Parse("4338d7d2f217486a8790a4982644c15f")
    };

    public static readonly CircleDefinition ChatCircle = new()
    {
        Id = Guid.Parse("55900e0ab05347dca85c5ac2514e7fd3"),
        Name = "Chat",
        Slug = (OdinSlug)"chat",
        Description = "Members can chat with you",
        Emoji = "💬",
        AppId = AppId,
        GrantOn = CircleGrantOn.Connect,
        Designation = CircleDesignation.Personal,
        DriveGrants = [CircleGrant(ChatDrive, WriteReact)],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Chat", (OdinSlug)"chat",
        Drives:
        [
            new CreateDriveRequest
            {
                Name = "Chat Drive", TargetDrive = ChatDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"chat", DriveTypeSlug = (OdinSlug)"chat",
                AllowAnonymousReads = false,
                // TODO: should be owner-only, pending a decision on auto-provisioning; false so the Chat circle
                // can grant it.
                OwnerOnly = false
            },
            new CreateDriveRequest
            {
                Name = "Sticker Drive", TargetDrive = StickerDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"stickers", DriveTypeSlug = (OdinSlug)"sticker",
                AllowAnonymousReads = false, OwnerOnly = false
            },
            new CreateDriveRequest
            {
                Name = "Lists Drive", TargetDrive = ListsDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"lists", DriveTypeSlug = (OdinSlug)"list",
                AllowAnonymousReads = false, OwnerOnly = false,
                Attributes = new Dictionary<string, string> { { BuiltInDriveAttributes.IsCollaborativeChannel, bool.TrueString } }
            }
        ],
        Circles: [ChatCircle],
        Grants:
        [
            Grant(FeedApp.FeedDrive, DrivePermission.ReadWrite),
            Grant(ChatDrive, DrivePermission.ReadWrite),
            Grant(ListsDrive, DrivePermission.ReadWrite),
            // Read and Write, decided for Chat alone: Feed and Mail hold Read only (#1614).  Its contact writes still
            // go through ContactService (ManageContacts), which keeps the per-app data a direct drive write would wipe
            Grant(ContactsApp.ContactDrive, ReadWriteOnly),
            // Read, which carries the drive's storage key: profile edits go through the Profile attribute API
            // (ManageProfile), which needs that key and adds the Write itself
            Grant(ContactsApp.ProfileDrive, DrivePermission.Read),
            Grant(MomentsApp.MomentsDrive, DrivePermission.ReadWrite),
            Grant(StickerDrive, DrivePermission.ReadWrite),
            Grant(FeedApp.PublicPostsChannelDrive, DrivePermission.ReadWrite),
            Grant(WebDropApp.WebDropDrive, ReadWriteOnly),
            // Browser-made, so absent at setup when Chat is registered: Chat is granted each when a password login makes
            // it (Provisioner.EnsureAppOfBrowserMadeDriveAsync), and the login's backfill locks its copy of the drive's
            // key for Chat.  Not when an app's install makes it: then Chat's client asks
            Grant(VaultApp.VaultDrive, ReadWriteOnly),
            Grant(EmailApp.EmailDrive, ReadWriteOnly),
            Grant(FilesyncApp.FilesyncDrive, DrivePermission.ReadWrite),
            Grant(LocationApp.LocationDrive, DrivePermission.ReadWrite),
            Grant(PhotosApp.PhotosDrive, DrivePermission.ReadWrite)
        ],
        Permissions: new PermissionSet(
            PermissionKeys.ReadConnections,
            PermissionKeys.SendPushNotifications,
            PermissionKeys.ReadConnectionRequests,
            PermissionKeys.SendIntroductions,
            PermissionKeys.UseTransitRead,
            PermissionKeys.UseTransitWrite,
            // Writes to the ContactDrive funnel through the Contact API (/api/v2/contacts), which
            // requires ManageContacts. Granted by default so the Chat app can manage contacts.
            PermissionKeys.ManageContacts,
            // Writes to the ProfileDrive funnel through the Profile attribute API, which requires
            // ManageProfile: Chat holds Read only on the drive, so this is its only way to edit profile attributes.
            PermissionKeys.ManageProfile,
            // Lets the Chat app list circles' members. Adding to a circle it owns needs no key (#1809).
            PermissionKeys.ReadCircleMembership,
            // Kept for Chat alone: it adds people to circles it does not own -- Friends (Contacts) and
            // Emergency Location Access (Location) -- which ownership alone would refuse.
            PermissionKeys.ManageCircleMembership,
            // Posting, following and the static files the public posts publish, as the Feed app does
            PermissionKeys.ManageFeed,
            PermissionKeys.PublishStaticContent,
            PermissionKeys.ReadWhoIFollow,
            PermissionKeys.ReadMyFollowers))
    {
        RegisteredName = "Homebase - Chat",
        // The Chat circle (granted on connect) carries ChatDrive; this goes to the members of the circles Chat's
        // registration authorizes, which is none (the retired system circles used to be, #1809).  An older identity's
        // registration may also hold Lists and Moments here: v22 adds what is missing and takes nothing away
        CircleMemberGrants =
        [
            Grant(ChatDrive, WriteReact)
        ]
    };
}
