using System;
using System.Collections.Generic;
using System.Linq;

namespace Odin.Services.Apps.Platform;

/// <summary>
/// The core of the platform: every identity has these apps, and the owner can neither uninstall nor revoke one (#2138);
/// one revoked before that may be restored.  With the owner console, which is not an app on this list but is core all
/// the same (<see cref="OwnerConsoleApp"/>).
/// </summary>
/// <remarks>
/// The optional apps every identity starts with are <see cref="PreinstalledApps"/>; the apps installed on demand are
/// <see cref="KnownApps"/>.  An app is on exactly one of the three lists, and the list decides what the owner may do.
/// </remarks>
public static class CoreApps
{
    public static readonly IReadOnlyList<AppDefinition> Apps =
    [
        ChatApp.Definition,
        ContactsApp.Definition,
        FeedApp.Definition,
        HomePageApp.Definition,
        RecoveryApp.Definition,
        SystemApp.Definition,
    ];

    /// <summary>True for the owner console and every app on <see cref="Apps"/>: never uninstalled or revoked.</summary>
    public static bool Contains(Guid appId) => OwnerConsoleApp.IsOwnerConsole(appId) || AppIds.Contains(appId);

    private static readonly HashSet<Guid> AppIds = Apps.Select(a => a.AppId).ToHashSet();
}
