using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>Homebase Photos (Photobase): photos the owner keeps and shares.  A pre-installed app (#2136).</summary>
public static class PhotosApp
{
    // The ids first: other apps' definitions read them while this one may still be being made

    /// <summary>The id Photobase registers with (chat-kmp <c>PhotobaseProtocol.AppId</c>).</summary>
    public static readonly Guid AppId = Guid.Parse("704334ede383476bb82e2b0d5bab36fd");

    /// <summary>The Photobase app's drive (chat-kmp <c>PhotobaseProtocol</c>).  DO NOT CHANGE IT.</summary>
    public static readonly TargetDrive PhotosDrive = new()
    {
        Alias = Guid.Parse("e3e5d4ed-462a-4fc0-835c-2d3722820be8"),
        Type = Guid.Parse("764a8e3a-13b9-46e1-b53f-092679dc9953")
    };

    // Its members read, react and comment.  No Write: drive Write lets a member add files anywhere, whatever their share
    // rows say.  An identity that installed the
    // app first holds the circle under another id; it is found by its slug (CircleDefinitionService.EnsureCircleExistsAsync).
    public static readonly CircleDefinition PhotosCircle = new()
    {
        Id = Guid.Parse("49f65048debb460ab5572095e9900125"),
        Name = "Photos",
        Slug = (OdinSlug)"photobase",
        Description = "People who can see the photos you share through Homebase Photos",
        Emoji = "📷",
        AppId = AppId,
        GrantOn = CircleGrantOn.None,
        Designation = CircleDesignation.Personal,
        DriveGrants = [CircleGrant(PhotosDrive, DrivePermission.Read | DrivePermission.React | DrivePermission.Comment)],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Homebase Photos", (OdinSlug)"photobase",
        Drives:
        [
            // SelectiveShare, as the app creates it: the owner's browser makes it with its keys at a password login
            // (PlatformApps.BrowserMadeDrives), never the server
            new CreateDriveRequest
            {
                Name = "Photos", TargetDrive = PhotosDrive, Metadata = "Photos and videos backed up by Homebase Photos",
                AppId = AppId, DriveSlug = (OdinSlug)"photos", DriveTypeSlug = (OdinSlug)"photos",
                AllowAnonymousReads = false, OwnerOnly = false, SharingModel = DriveSharingModel.SelectiveShare
            }
        ],
        Circles: [PhotosCircle],
        // Registered as Photobase registers itself (chat-kmp photobaseAppRegistration)
        Grants: [Grant(PhotosDrive, DrivePermission.ReadWrite)],
        Permissions: new PermissionSet())
    {
        RegisteredName = "Homebase Photos"
    };
}
