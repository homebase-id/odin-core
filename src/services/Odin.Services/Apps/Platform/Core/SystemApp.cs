using System;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>
/// The platform itself, as an app: it owns the transient drive.  A core app.
/// </summary>
public static class SystemApp
{
    /// <summary>
    /// Owns every drive that ships with an identity and has no other app, so that no drive has a null <c>AppId</c>.
    /// </summary>
    /// <remarks>
    /// <c>docs/archive/drive-addressing.md</c> requires <c>AppId</c> and <c>DriveSlug</c> to be set together or
    /// both NULL: NULLs are distinct in a unique index, so a slug on an <c>AppId</c>-less row is not
    /// covered by <c>UNIQUE(identityId, AppId, DriveSlug)</c> and two drives could claim the same one.
    /// Giving the system drives a real owner satisfies that invariant and makes them slug-addressable.
    /// <para>
    /// The same id as <see cref="OwnerConsoleApp.AppId"/>: see there for why both names exist.
    /// </para>
    /// </remarks>
    public static readonly Guid AppId = Guid.Parse("ac126e09-54cb-4878-a690-856be692da16");

    public static readonly AppDefinition Definition = new(
        AppId, "System", (OdinSlug)"system",
        Drives:
        [
            new CreateDriveRequest
            {
                Name = "Transient temp drive", TargetDrive = SystemDriveConstants.TransientTempDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"transient", DriveTypeSlug = (OdinSlug)"transient",
                AllowAnonymousReads = false, OwnerOnly = false
            }
        ],
        Circles: [],
        Grants: [Grant(SystemDriveConstants.TransientTempDrive, DrivePermission.ReadWrite)],
        Permissions: new PermissionSet())
    {
        RegisteredName = "Homebase - System"
    };
}
