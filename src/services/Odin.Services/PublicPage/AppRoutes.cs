#nullable enable
using System;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Odin.Services.PublicPage.Sites;

namespace Odin.Services.PublicPage;

/// <summary>
/// The addresses the browser app has a page for, besides those of a site. They are the routes of odin-js (public-app
/// src/app/App.tsx): a fixture in both repos has them, with a test in each, so a route that is added there is added here.
/// </summary>
public static class AppRoutes
{
    /// <summary>Of the app itself, and not pages of anyone's: they aren't indexed, and no page of a site can have the name</summary>
    internal static readonly string[] Working =
        ["action", "authorization-code-callback", "card", "home-preview", "linked", "ping", "preview"];

    /// <summary>As the app writes them: what starts with a colon stands for any name</summary>
    internal static readonly string[] All =
    [
        .. OlderLayouts.Paths, .. Working.Select(name => $"/{name}"),
        "/posts/:channelKey", "/posts/:channelKey/:postKey", "/posts/:channelKey/:postKey/:attachmentKey"
    ];

    private static readonly string[][] Routes = All.Select(route => route.Split('/')).ToArray();

    /// <summary>Whether one of them is at this path, as the browser's router has it: in any case, with or without a slash at the end</summary>
    public static bool Has(PathString path)
    {
        var names = SsrUrlHelper.CanonicalPath(path.Value).Split('/');
        return Routes.Any(route => route.Length == names.Length && route.Zip(names).All(pair =>
            pair.First.StartsWith(':') ? pair.Second.Length > 0 : pair.First.Equals(pair.Second, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Whether one of them is, and it is a page of the website and not a working address of the app</summary>
    internal static bool IsPage(PathString path) =>
        Has(path) && !Working.Contains(SsrUrlHelper.CanonicalPath(path.Value).TrimStart('/'), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether this is the address of a file, and not of a page: it has an extension, or is under /.well-known. A channel or
    /// a post can have a dot in its name, and a page of a site can't.
    /// </summary>
    public static bool IsFile(PathString path) =>
        (path.StartsWithSegments("/.well-known") || Path.HasExtension(SsrUrlHelper.CanonicalPath(path.Value))) && !Has(path);
}
