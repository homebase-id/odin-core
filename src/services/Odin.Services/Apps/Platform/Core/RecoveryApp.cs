using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>Recovery: the shards of other identities' recovery keys this identity holds.  A core app.</summary>
public static class RecoveryApp
{
    // The ids first: other apps' definitions read them while this one may still be being made
    public static readonly Guid AppId = Guid.Parse("bc2fbb10-7574-4792-8db6-23c9b725a1d8");

    // DO NOT CHANGE A DRIVE'S ALIAS OR TYPE: the drive exists on identities, and its alias is its storage id.
    public static readonly TargetDrive ShardRecoveryDrive = new()
    {
        Alias = Guid.Parse("46242d0d67604b2aa683f05cd48d4aef"),
        Type = Guid.Parse("43138ae90206480b9ff493580ca147ee")
    };

    public static readonly OdinSlug AppSlug = (OdinSlug)"recovery";

    /// <summary>The Shard Recovery drive's slug: what another identity names it by when it deals a shard here.</summary>
    public static readonly OdinSlug ShardRecoveryDriveSlug = (OdinSlug)"shard-recovery";

    public static readonly CircleDefinition RecoveryCircle = new()
    {
        Id = Guid.Parse("c570d12b688f40c685c6da056979cef3"),
        Name = "Recovery",
        Slug = (OdinSlug)"recovery",
        Description = "You'll hold a small piece of their recovery key so they can get back in if they lose their password. It takes almost no space.",
        Emoji = "🔑",
        AppId = AppId,
        // Review, not OwnFlowConnect: a member may write a shard of their recovery key into your drive,
        // and you become part of how they get back in, so it should never be reachable through an app's
        // own consent flow without the owner having vetted the person. Review is also the only tier that may carry
        // read grants and permission keys, which recovery is likelier than most to need.
        GrantOn = CircleGrantOn.Review,
        Designation = CircleDesignation.Personal,
        DriveGrants = [CircleGrant(ShardRecoveryDrive, DrivePermission.Write)],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Recovery", AppSlug,
        Drives:
        [
            new CreateDriveRequest
            {
                Name = "Shard Recovery Drive", TargetDrive = ShardRecoveryDrive, Metadata = "",
                AppId = AppId, DriveSlug = ShardRecoveryDriveSlug, DriveTypeSlug = (OdinSlug)"shard-recovery",
                AllowAnonymousReads = false, OwnerOnly = false
            }
        ],
        Circles: [RecoveryCircle],
        Grants: [Grant(ShardRecoveryDrive, DrivePermission.ReadWrite)],
        Permissions: new PermissionSet())
    {
        RegisteredName = "Homebase - Recovery"
    };
}
