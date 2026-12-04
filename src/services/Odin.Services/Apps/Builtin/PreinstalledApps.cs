using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core;
using Odin.Services.Authorization.Permissions;

namespace Odin.Services.Apps.Builtin;

/// <summary>
/// The optional apps every identity starts with: provisioned like the <see cref="CoreApps"/> (registered, their drives
/// and circles made), but the owner may uninstall each, its drives and circles with it, and an upgrade doesn't bring it
/// back (#2138).
/// </summary>
/// <remarks>
/// Self-contained on purpose: this list is to move to configuration, so it names only its own apps and what they own.
/// </remarks>
public static class PreinstalledApps
{
    public static readonly IReadOnlyList<WellknownAppDefinition> Apps =
    [
        new(SystemAppConstants.EmailAppId, "Email", (OdinSlug)"email",
            Drives: [BuiltinDrives.EmailDrive],
            Circles: [BuiltinCircles.EmailCircle],
            Permissions: new PermissionSet()),

        new(SystemAppConstants.LocationAppId, "Location", (OdinSlug)"location",
            Drives: [BuiltinDrives.LocationDrive],
            Circles: [BuiltinCircles.EmergencyLocationAccessCircle],
            Permissions: new PermissionSet()),

        new(SystemAppConstants.MomentsAppId, "Moments", (OdinSlug)"moments",
            Drives: [BuiltinDrives.MomentsDrive],
            Circles: [BuiltinCircles.MomentsCircle],
            Permissions: new PermissionSet()),

        new(SystemAppConstants.WebdropAppId, "Webdrop", (OdinSlug)"webdrop",
            Drives: [BuiltinDrives.WebDropDrive],
            Circles: [BuiltinCircles.WebdropCircle],
            Permissions: new PermissionSet(
                PermissionKeys.ReadConnections,
                PermissionKeys.SendPushNotifications,
                PermissionKeys.ReadConnectionRequests,
                PermissionKeys.SendIntroductions,
                PermissionKeys.UseTransitRead,
                PermissionKeys.UseTransitWrite,
                PermissionKeys.ManageContacts,
                PermissionKeys.ManageProfile,
                PermissionKeys.ReadCircleMembership)),

        new(SystemAppConstants.VaultAppId, "Vault", (OdinSlug)"vault",
            Drives: [BuiltinDrives.VaultDrive],
            Circles: [BuiltinCircles.VaultCircle],
            Permissions: new PermissionSet()),

        new(SystemAppConstants.FilesyncAppId, "Homebase Filesync", (OdinSlug)"filesync",
            Drives: [BuiltinDrives.FilesyncDrive],
            Circles: [BuiltinCircles.FilesyncCircle],
            Permissions: new PermissionSet()),

        new(SystemAppConstants.PhotobaseAppId, "Homebase Photos", (OdinSlug)"photobase",
            Drives: [BuiltinDrives.PhotobaseDrive],
            Circles: [BuiltinCircles.PhotobaseCircle],
            Permissions: new PermissionSet()),
    ];

    /// <summary>
    /// True for every app on <see cref="Apps"/>, and for Lists and Mail, which have no entry but own a drive every
    /// identity is given (<c>BuiltinProvisioner.CarryOverDrives</c>).
    /// </summary>
    public static bool Contains(Guid appId) => AppIds.Contains(appId);

    private static readonly HashSet<Guid> AppIds =
    [
        ..Apps.Select(a => a.AppId),
        SystemAppConstants.ListsAppId,
        SystemAppConstants.MailAppId,
    ];
}
