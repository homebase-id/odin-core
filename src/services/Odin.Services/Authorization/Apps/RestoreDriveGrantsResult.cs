using System.Collections.Generic;
using Odin.Services.Authorization.ExchangeGrants;

namespace Odin.Services.Authorization.Apps;

/// <summary>What <c>app-drive-management/restore-grants</c> did to the calling app's grants on drives it owns.</summary>
public class RestoreDriveGrantsResult
{
    /// <summary>Each grant widened or added, as it is now.</summary>
    public List<PermissionedDrive> Widened { get; init; } = [];

    /// <summary>
    /// Each one the app can't widen itself, with the permission it would have: one adding Read where its grant carries no
    /// key of the drive's, or on a zero-knowledge drive.  The owner grants these, on the console's permission page.
    /// </summary>
    public List<PermissionedDrive> NeedTheOwner { get; init; } = [];
}
