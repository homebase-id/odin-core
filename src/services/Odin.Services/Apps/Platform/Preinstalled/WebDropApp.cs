using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>WebDrop: files dropped to the identity by a link.  A pre-installed app.</summary>
public static class WebDropApp
{
    // The ids first: other apps' definitions read them while this one may still be being made
    public static readonly Guid AppId = Guid.Parse("17bbd664-eed2-44d9-a66c-ddd310762b32");

    /// <summary>The Webdrop app's drive (chat-kmp <c>webDropLabeledDrive</c>).  DO NOT CHANGE ITS ALIAS OR TYPE.</summary>
    public static readonly TargetDrive WebDropDrive = new()
    {
        Alias = Guid.Parse("6d1711af-8b93-43ef-b798-b84d51f25828"),
        Type = Guid.Parse("edee430a-73d4-49ae-a9ae-2d3091957702")
    };

    public static readonly CircleDefinition WebDropCircle = new()
    {
        Id = Guid.Parse("a510f814c6054a5c8bddcc0fbd2f627a"),
        Name = "Webdrop",
        Slug = (OdinSlug)"webdrop",
        Description = "Members can drop files to you",
        Emoji = "📥",
        AppId = AppId,
        GrantOn = CircleGrantOn.None,
        Designation = CircleDesignation.Personal,
        DriveGrants = [CircleGrant(WebDropDrive, WriteReact)],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Webdrop", (OdinSlug)"webdrop",
        Drives:
        [
            new CreateDriveRequest
            {
                Name = "WebDrop", TargetDrive = WebDropDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"webdrop", DriveTypeSlug = (OdinSlug)"webdrop",
                // Anyone reads a drop by the unique id its link carries; nobody but the owner lists them
                AllowAnonymousReads = true, BlockEnumeration = true, OwnerOnly = false
            }
        ],
        Circles: [WebDropCircle],
        Grants: [Grant(WebDropDrive, DrivePermission.ReadWrite)],
        // Its permission keys mirror Chat's
        Permissions: new PermissionSet(
            PermissionKeys.ReadConnections,
            PermissionKeys.SendPushNotifications,
            PermissionKeys.ReadConnectionRequests,
            PermissionKeys.SendIntroductions,
            PermissionKeys.UseTransitRead,
            PermissionKeys.UseTransitWrite,
            PermissionKeys.ManageContacts,
            PermissionKeys.ManageProfile,
            PermissionKeys.ReadCircleMembership))
    {
        RegisteredName = "Homebase - Webdrop"
    };
}
