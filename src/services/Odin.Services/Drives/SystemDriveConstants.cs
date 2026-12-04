using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core;
using Odin.Services.Drives.Management;

namespace Odin.Services.Drives;

/// <summary>
/// What is left of the old drive constants after the app tree took them over.
/// </summary>
/// <remarks>
/// Nearly everything moved: each drive is declared in the file of the app that owns it (<c>Apps/Platform/</c>), and the
/// set the owner may not modify is <c>PlatformApps.ProtectedDrives</c>.  What is left is the transient drive's identity,
/// which still has ~96 references, and the channel type.
/// </remarks>
public static class SystemDriveConstants
{
    /// <summary>The transient drive: files staged there only to be sent, never kept.</summary>
    public static bool IsTransientTempDrive(System.Guid driveId) => driveId == TransientTempDrive.Alias.Value;

    //
    // DO NOT CHANGE ANY VALUES
    //

    /// <summary>The type shared by Public Posts and every user-created channel drive.</summary>
    /// <remarks>Declared here, reading nothing, so the app definitions can read it while they are being made.</remarks>
    public static readonly Guid ChannelDriveType = Guid.Parse("8f448716-e34c-edf9-0141-45e043ca6612");

    public static readonly TargetDrive TransientTempDrive = new()
    {
        Alias = Guid.Parse("90f5e74ab7f9efda0ac298373a32ad8c"),
        Type = Guid.Parse("90f5e74ab7f9efda0ac298373a32ad8c"),
    };

    
}
