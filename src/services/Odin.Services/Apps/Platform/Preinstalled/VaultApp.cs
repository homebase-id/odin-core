using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>Vault: the owner's zero-knowledge vault, and the Wallet drive.  A pre-installed app.</summary>
public static class VaultApp
{
    // The ids first: other apps' definitions read them while this one may still be being made
    public static readonly Guid AppId = Guid.Parse("6d38d41a-99f5-4f45-a591-9862d83e1fc8");

    /// <summary>The Vault app's drive (chat-kmp <c>vaultLabeledDrive</c>).</summary>
    /// <remarks>
    /// These are chat-kmp's values, and they are what identities actually have -- odin-core named a
    /// different drive entirely, so the v13 -&gt; v14 stamp would have looked for one nobody has.
    /// <para>
    /// Two things about them are deliberate rather than overlooked.  The alias is the RFC 4122 example
    /// uuid, and the type is <see cref="ContactsApp.ContactDrive"/>'s: chat-kmp calls the pair a placeholder until
    /// the server feature ships.  So this is the only drive whose type is shared -- a query by that type
    /// returns Contacts and Vault both, and the type slug is one name for two drives.  Replace both here
    /// and in chat-kmp together when the real guids land.
    /// </para>
    /// </remarks>
    public static readonly TargetDrive VaultDrive = new()
    {
        Alias = Guid.Parse("f47ac10b58cc4372a5670e02b2c3d479"),
        Type = Guid.Parse("70e92f0f94d05f5c7dcd36466094f3a5")
    };

    /// <summary>
    /// The Wallet drive: Vault's, though not one of <see cref="Definition"/>'s drives.  It stopped being given to new
    /// identities in v14 (<c>V13ToV14VersionMigrationService</c>); the ones that have it keep it, under the owner-console
    /// address the drive table migration gave it, and the owner may change it as any drive of their own.
    /// </summary>
    public static readonly TargetDrive WalletDrive = new()
    {
        Alias = Guid.Parse("a6f991e214b11c8c9796f664e1ec0cac"),
        Type = Guid.Parse("597241530e3ef24b28b9a75ec3a5c45c")
    };

    public static readonly CircleDefinition VaultCircle = new()
    {
        Id = Guid.Parse("d6529de8b0e94da5a1f676f272da8346"),
        Name = "Vault",
        Slug = (OdinSlug)"vault",
        Description = "Members can use your vault",
        Emoji = "🔒",
        AppId = AppId,
        GrantOn = CircleGrantOn.None,
        Designation = CircleDesignation.Personal,
        DriveGrants = [CircleGrant(VaultDrive, DrivePermission.ReadWrite)],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Vault", (OdinSlug)"vault",
        Drives:
        [
            // Private from the start (docs/zero-knowledge-drive-api-plan.md, 4.7): the owner's browser creates it with
            // its keys at setup or a password login, so the server never sees its key.  An identity that already has a
            // Vault keeps it as it is, Collaborative until the owner upgrades it.
            new CreateDriveRequest
            {
                Name = "Vault", TargetDrive = VaultDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"vault", DriveTypeSlug = (OdinSlug)"vault",
                AllowAnonymousReads = false, OwnerOnly = true, SharingModel = DriveSharingModel.Private
            }
        ],
        Circles: [VaultCircle],
        Grants: [Grant(VaultDrive, DrivePermission.ReadWrite)],
        Permissions: new PermissionSet(
            PermissionKeys.ReadConnections,
            PermissionKeys.SendPushNotifications))
    {
        RegisteredName = "Homebase - Vault"
    };
}
