using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>Moments: moments shared with the identity.  A pre-installed app.</summary>
public static class MomentsApp
{
    // The ids first: other apps' definitions read them while this one may still be being made
    public static readonly Guid AppId = Guid.Parse("c61f5410-93d4-48dd-984a-965f0498e95e");

    // DO NOT CHANGE A DRIVE'S ALIAS OR TYPE: the drive exists on identities, and its alias is its storage id.
    public static readonly TargetDrive MomentsDrive = new()
    {
        Alias = Guid.Parse("a85f8562-6c74-4947-896b-619812cafccc"),
        Type = Guid.Parse("4338d7d2-f217-486a-8790-a4982644c15f")
    };

    public static readonly CircleDefinition MomentsCircle = new()
    {
        Id = Guid.Parse("2942b45424164f85b37842d5e25388ed"),
        Name = "Moments",
        Slug = (OdinSlug)"moments",
        Description = "Members can share moments with you",
        Emoji = "✨",
        AppId = AppId,
        GrantOn = CircleGrantOn.Review,
        Designation = CircleDesignation.Personal,
        DriveGrants = [CircleGrant(MomentsDrive, WriteReact)],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Moments", (OdinSlug)"moments",
        Drives:
        [
            new CreateDriveRequest
            {
                Name = "Moments Drive", TargetDrive = MomentsDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"moments", DriveTypeSlug = (OdinSlug)"list",
                AllowAnonymousReads = false, OwnerOnly = false
            }
        ],
        Circles: [MomentsCircle],
        Grants: [Grant(MomentsDrive, DrivePermission.ReadWrite)],
        Permissions: new PermissionSet(
            PermissionKeys.ReadConnections,
            PermissionKeys.SendPushNotifications,
            PermissionKeys.ReadConnectionRequests,
            PermissionKeys.UseTransitRead,
            PermissionKeys.UseTransitWrite))
    {
        RegisteredName = "Homebase - Moments"
    };
}
