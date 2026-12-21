using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>Homebase Filesync: files the owner syncs and shares.  A pre-installed app (#2136).</summary>
public static class FilesyncApp
{
    // The ids first: other apps' definitions read them while this one may still be being made

    /// <summary>The id the Filesync desktop app and chat-kmp register with (filesync <c>app.rs</c>, <c>filesyncAppRegistration</c>).</summary>
    public static readonly Guid AppId = Guid.Parse("03ae1a49cdae483f9da7fedc0e8f20b9");

    /// <summary>The Filesync app's drive (filesync <c>app.rs</c>, chat-kmp <c>FilesyncProtocol</c>).  DO NOT CHANGE IT.</summary>
    public static readonly TargetDrive FilesyncDrive = new()
    {
        Alias = Guid.Parse("cfceb937-b868-496b-91cb-3402f18320f8"),
        Type = Guid.Parse("5da48122-e946-487a-8b9d-589642f3c91d")
    };

    // As the app declares it (chat-kmp filesyncAppRegistration): its members read, react and comment.  No Write: drive
    // Write lets a member add files anywhere, whatever their share rows say.  An identity that installed the app first
    // holds the circle under another id; it is found by its slug (CircleDefinitionService.EnsureCircleExistsAsync).
    public static readonly CircleDefinition FilesyncCircle = new()
    {
        Id = Guid.Parse("0b0f1f3619d343c49ae1b812f93d9e8a"),
        Name = "Filesync",
        Slug = (OdinSlug)"filesync",
        Description = "People who can see the files you share through Homebase Filesync",
        Emoji = "📁",
        AppId = AppId,
        GrantOn = CircleGrantOn.None,
        Designation = CircleDesignation.Personal,
        DriveGrants = [CircleGrant(FilesyncDrive, ReadReactComment)],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Homebase Filesync", (OdinSlug)"filesync",
        Drives:
        [
            // SelectiveShare, as the app creates it: the owner's browser makes it with its keys at a password login
            // (PlatformApps.BrowserMadeDrives), never the server, with these settings (missing-drives).  Every payload
            // with its hashes: Filesync's clients always send them, and the server verifies the bytes against them
            new CreateDriveRequest
            {
                Name = "Filesync", TargetDrive = FilesyncDrive, Metadata = "Files synced with your computers by Homebase Filesync",
                AppId = AppId, DriveSlug = (OdinSlug)"filesync", DriveTypeSlug = (OdinSlug)"filesync",
                AllowAnonymousReads = false, OwnerOnly = false, SharingModel = DriveSharingModel.SelectiveShare,
                RequirePayloadHashes = true
            }
        ],
        Circles: [FilesyncCircle],
        // Registered as the app registers itself (chat-kmp filesyncAppRegistration): its own drive, and no permission keys
        Grants: [Grant(FilesyncDrive, DrivePermission.ReadWrite | DrivePermission.React | DrivePermission.Comment)],
        Permissions: new PermissionSet())
    {
        RegisteredName = "Homebase Filesync"
    };
}
