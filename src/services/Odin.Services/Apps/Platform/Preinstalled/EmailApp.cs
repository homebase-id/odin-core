using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>Email: the zero-knowledge drive the Email setup app keeps its keys in.  A pre-installed app.</summary>
public static class EmailApp
{
    // The ids first: other apps' definitions read them while this one may still be being made
    public static readonly Guid AppId = Guid.Parse("4027937f-8a90-4f60-a5c3-18b850398482");

    /// <summary>
    /// The Email setup app's drive (chat-kmp <c>emailLabeledDrive</c>). Holds the OpenPGP secret
    /// keyrings, the current-key pointer, and the issued app-password credential files.
    /// Read+Write on this drive is the authorization for every <c>/api/v2/mail</c> action.
    /// DO NOT CHANGE ITS ALIAS OR TYPE.
    /// </summary>
    public static readonly TargetDrive EmailDrive = new()
    {
        Alias = Guid.Parse("92bbcad8-3558-417b-9376-9976c086a674"),
        Type = Guid.Parse("37e3480a-4cd7-4a41-a421-ed49866bf07e")
    };

    public static readonly CircleDefinition EmailCircle = new()
    {
        Id = Guid.Parse("e210f78d11b7473f9ca8a837f7da369d"),
        Name = "Email",
        Slug = (OdinSlug)"email",
        Description = "Members can use your email drive",
        Emoji = "✉️",
        AppId = AppId,
        GrantOn = CircleGrantOn.None,
        Designation = CircleDesignation.Personal,
        DriveGrants = [CircleGrant(EmailDrive, DrivePermission.ReadWrite)],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Email", (OdinSlug)"email",
        Drives:
        [
            // Private from the start, as Vault's is: it holds the OpenPGP keyring (docs/zero-knowledge-drive-api-plan.md,
            // 4.8).  An identity that already has an Email drive keeps it as it is, Collaborative until the owner
            // upgrades it.
            new CreateDriveRequest
            {
                Name = "Email", TargetDrive = EmailDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"email", DriveTypeSlug = (OdinSlug)"email",
                AllowAnonymousReads = false, OwnerOnly = true, SharingModel = DriveSharingModel.Private
            }
        ],
        Circles: [EmailCircle],
        Grants: [Grant(EmailDrive, DrivePermission.ReadWrite)],
        Permissions: new PermissionSet())
    {
        RegisteredName = "Homebase - Email"
    };
}
