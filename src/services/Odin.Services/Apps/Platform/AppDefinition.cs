using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;

namespace Odin.Services.Apps.Platform;

#nullable enable

/// <summary>
/// One app the platform knows, with everything about it: its id and address, the drives and circles it owns, the drive
/// grants and permission keys its registration asks for, on its own drives and other apps'.  Every app on
/// <see cref="CoreApps"/>, <see cref="PreinstalledApps"/> and <see cref="KnownApps"/> is one of these, declared in its own
/// file; everything else (<see cref="PlatformApps"/>) is worked out from the lists.
/// </summary>
/// <param name="AppSlug">
/// The app half of <c>/apps/{appSlug}/drives/{driveSlug}</c>.  Immutable once an identity has registered the app, since
/// other identities resolve against it.
/// </param>
/// <param name="Drives">The drives this app owns.  Not the drives it is granted: see <see cref="Grants"/>.</param>
/// <param name="Circles">The circles this app owns, drive grants included.  Each grants only drives its own app owns.</param>
/// <param name="Grants">The drive grants its registration asks for: on its own drives and on other apps'.</param>
/// <param name="Permissions">Identity-wide permission keys its registration asks for.</param>
/// <remarks>
/// Whether the owner may uninstall or revoke it is the list it is on: <see cref="CoreApps"/>, never;
/// <see cref="PreinstalledApps"/> and <see cref="KnownApps"/>, yes (#2138).
/// </remarks>
public sealed record AppDefinition(
    Guid AppId,
    string Name,
    OdinSlug AppSlug,
    IReadOnlyList<CreateDriveRequest> Drives,
    IReadOnlyList<CircleDefinition> Circles,
    IReadOnlyList<PermissionedDrive> Grants,
    PermissionSet Permissions)
{
    /// <summary>
    /// The name it is registered under, when the platform registers it (a core or pre-installed app); null for an app
    /// only its own install registers (<see cref="KnownApps"/>).
    /// </summary>
    public string? RegisteredName { get; init; }

    /// <summary>
    /// What its registration gives the members of its authorized circles.  Null for none at all, which is not the same
    /// stored value as an empty grant.
    /// </summary>
    public IReadOnlyList<PermissionedDrive>? CircleMemberGrants { get; init; } = [];

    /// <summary>
    /// The registration the platform makes for it (<see cref="Provisioner"/>), a new copy each time: null when the
    /// platform doesn't register it.  Without the slug, which <see cref="Provisioner"/> applies.
    /// </summary>
    public AppRegistrationRequest? Registration => RegisteredName == null
        ? null
        : new AppRegistrationRequest
        {
            AppId = AppId,
            Name = RegisteredName,
            AuthorizedCircles = [],
            CircleMemberPermissionGrant = CircleMemberGrants == null
                ? null
                : new PermissionSetGrantRequest { Drives = ToRequests(CircleMemberGrants), PermissionSet = new PermissionSet() },
            Drives = ToRequests(Grants),
            PermissionSet = Permissions
        };

    private static List<DriveGrantRequest> ToRequests(IEnumerable<PermissionedDrive> grants) =>
        grants.Select(g => CircleGrant(g.Drive, g.Permission)).ToList();

    //
    // Helpers for the app files
    //

    internal const DrivePermission WriteReact = DrivePermission.Write | DrivePermission.React;

    /// <summary>Read and Write, without the React and Comment <see cref="DrivePermission.ReadWrite"/> carries.</summary>
    internal const DrivePermission ReadWriteOnly = DrivePermission.Read | DrivePermission.Write;

    internal const DrivePermission ReadReactComment = DrivePermission.Read | DrivePermission.React | DrivePermission.Comment;

    internal static PermissionedDrive Grant(TargetDrive drive, DrivePermission permission) =>
        new() { Drive = drive, Permission = permission };

    internal static DriveGrantRequest CircleGrant(TargetDrive drive, DrivePermission permission) =>
        new() { PermissionedDrive = Grant(drive, permission) };
}
