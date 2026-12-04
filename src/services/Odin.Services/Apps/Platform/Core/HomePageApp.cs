using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>HomePage: the identity's public home page and its configuration.  A core app.</summary>
public static class HomePageApp
{
    // The ids first: other apps' definitions read them while this one may still be being made
    public static readonly Guid AppId = Guid.Parse("135b6399-2d05-42d3-b1b6-124c2de6bd3f");

    // DO NOT CHANGE A DRIVE'S ALIAS OR TYPE: the drive exists on identities, and its alias is its storage id.
    public static readonly TargetDrive HomePageConfigDrive = new()
    {
        Alias = Guid.Parse("ec83345af6a747d4404ef8b0f8844caa"),
        Type = Guid.Parse("597241530e3ef24b28b9a75ec3a5c45c")
    };

    public static readonly CircleDefinition HomePageCircle = new()
    {
        Id = Guid.Parse("9a4b1ce10cf64063900442b4bdf9a78b"),
        Name = "HomePage",
        Slug = (OdinSlug)"homepage",
        Description = "Members can use your home page",
        Emoji = "🏠",
        AppId = AppId,
        GrantOn = CircleGrantOn.None,
        Designation = CircleDesignation.Personal,
        DriveGrants = [CircleGrant(HomePageConfigDrive, DrivePermission.ReadWrite)],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "HomePage", (OdinSlug)"homepage",
        Drives:
        [
            new CreateDriveRequest
            {
                Name = "Homepage Config", TargetDrive = HomePageConfigDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"home", DriveTypeSlug = (OdinSlug)"profile",
                AllowAnonymousReads = true, OwnerOnly = false
            }
        ],
        Circles: [HomePageCircle],
        Grants: [Grant(HomePageConfigDrive, DrivePermission.ReadWrite)],
        Permissions: new PermissionSet())
    {
        RegisteredName = "Homebase - HomePage"
    };
}
