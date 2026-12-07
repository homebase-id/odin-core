using System;
using System.Collections.Generic;
using System.Linq;

namespace Odin.Services.Apps.Platform;

/// <summary>
/// Apps the platform knows about that an identity does not start with: they own drives and circles, which arrive only
/// when the owner installs the app.  The owner may uninstall each, as any app that isn't one of the
/// <see cref="CoreApps"/>.
/// </summary>
public static class KnownApps
{
    public static readonly IReadOnlyList<AppDefinition> Apps =
    [
        CommunityApp.Definition,
        SocialSyncApp.Definition,
    ];

    public static bool Contains(Guid appId) => AppIds.Contains(appId);

    private static readonly HashSet<Guid> AppIds = Apps.Select(a => a.AppId).ToHashSet();
}
