using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>Contacts: the identity's contacts and its standard profile.  A core app.</summary>
public static class ContactsApp
{
    // The ids first: other apps' definitions read them while this one may still be being made
    public static readonly Guid AppId = Guid.Parse("a1a7bd26-7f52-461f-98cf-1f0ec969d97a");

    // DO NOT CHANGE A DRIVE'S ALIAS OR TYPE: the drive exists on identities, and its alias is its storage id.
    public static readonly TargetDrive ContactDrive = new()
    {
        Alias = Guid.Parse("2612429d1c3f037282b8d42fb2cc0499"),
        Type = Guid.Parse("70e92f0f94d05f5c7dcd36466094f3a5")
    };

    public static readonly TargetDrive ProfileDrive = new()
    {
        Alias = Guid.Parse("8f12d8c4933813d378488d91ed23b64c"),
        Type = Guid.Parse("597241530e3ef24b28b9a75ec3a5c45c")
    };

    public static readonly CircleDefinition FriendsCircle = new()
    {
        Id = Guid.Parse("3d594614f445f6b00014e9b77730b833"),
        Name = "Friends",
        Slug = (OdinSlug)"friends",
        Description = "Your friends",
        Emoji = "🤝",
        AppId = AppId,
        GrantOn = CircleGrantOn.None,
        Designation = CircleDesignation.Personal,
        DriveGrants = [CircleGrant(ProfileDrive, DrivePermission.Read)],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Contacts", (OdinSlug)"contacts",
        Drives:
        [
            new CreateDriveRequest
            {
                Name = "Contacts", TargetDrive = ContactDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"contacts", DriveTypeSlug = (OdinSlug)"contact",
                AllowAnonymousReads = false, OwnerOnly = true
            },
            new CreateDriveRequest
            {
                Name = "Standard Profile Info", TargetDrive = ProfileDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"profile", DriveTypeSlug = (OdinSlug)"profile",
                AllowAnonymousReads = true, OwnerOnly = false
            }
        ],
        Circles: [FriendsCircle],
        Grants: [Grant(ContactDrive, DrivePermission.ReadWrite), Grant(ProfileDrive, DrivePermission.ReadWrite)],
        // The identity's people, connection requests and general circles are Contacts' to keep; other apps go through it
        Permissions: new PermissionSet(
            // The Contact API (/api/v2/contacts), sync included
            PermissionKeys.ManageContacts,
            // The Profile attribute API
            PermissionKeys.ManageProfile,
            // Sync asks whether the contact is connected, and then reads their profile over peer
            PermissionKeys.ReadConnections,
            PermissionKeys.UseTransitRead,
            // Connection requests, sent and received: accepting, declining and disconnecting take ManageContacts
            PermissionKeys.ReadConnectionRequests,
            // Introducing contacts to each other, for itself and for other apps such as Chat's group members
            PermissionKeys.SendIntroductions,
            // Every circle and its members, other apps' included.  It changes only its own circles' members: each app
            // keeps its own circles
            PermissionKeys.ReadCircleMembership))
    {
        RegisteredName = "Homebase - Contacts"
    };
}
