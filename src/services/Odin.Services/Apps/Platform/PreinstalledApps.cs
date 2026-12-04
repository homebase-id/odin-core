using System;
using System.Collections.Generic;
using System.Linq;

namespace Odin.Services.Apps.Platform;

/// <summary>
/// The optional apps every identity starts with: provisioned like the <see cref="CoreApps"/> (registered, their drives
/// and circles made), but the owner may uninstall each, its drives and circles with it, and an upgrade doesn't bring it
/// back (#2138).
/// </summary>
/// <remarks>
/// Self-contained on purpose: this list is to move to configuration, so it names only its own apps.
/// </remarks>
public static class PreinstalledApps
{
    public static readonly IReadOnlyList<AppDefinition> Apps =
    [
        EmailApp.Definition,
        LocationApp.Definition,
        MomentsApp.Definition,
        WebDropApp.Definition,
        VaultApp.Definition,
        FilesyncApp.Definition,
        PhotosApp.Definition,
    ];

    public static bool Contains(Guid appId) => AppIds.Contains(appId);

    private static readonly HashSet<Guid> AppIds = Apps.Select(a => a.AppId).ToHashSet();
}
