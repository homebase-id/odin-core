
using System;
using Microsoft.AspNetCore.Http;

namespace Odin.Services.PublicPage;

public static class SsrUrlHelper
{
    /// <summary>The URL of the page itself, for canonical and og:url: no /ssr, query or trailing slash</summary>
    public static string CanonicalUrl(HttpRequest request) =>
        new UriBuilder(request.Scheme, request.Host.Host) { Path = CanonicalPath(request.Path.Value) }.ToString();

    /// <summary>
    /// The path without a leading /ssr segment or a trailing slash: /ssr/posts/blog/ssr-tips/ is /posts/blog/ssr-tips
    /// </summary>
    public static string CanonicalPath(string path)
    {
        const string prefix = "/" + LinkPreviewDefaults.SsrPath;
        path = (path ?? "").TrimEnd('/');
        // /ssr/home is the home page too
        if (path.Equals(prefix + "/home", StringComparison.OrdinalIgnoreCase)) return "/";
        if (path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)) return path[prefix.Length..];
        return path == "" || path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ? "/" : path;
    }
}
