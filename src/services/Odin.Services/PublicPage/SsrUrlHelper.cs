
using System;
using Microsoft.AspNetCore.Http;

namespace Odin.Services.PublicPage;

public static class SsrUrlHelper
{
    /// <summary>The URL of the page itself, for canonical and og:url: no query or trailing slash</summary>
    public static string CanonicalUrl(HttpRequest request) =>
        new UriBuilder(request.Scheme, request.Host.Host) { Path = CanonicalPath(request.Path.Value) }.ToString();

    /// <summary>
    /// The path without a leading /ssr segment or a trailing slash: /ssr/posts/blog/ssr-tips/ is /posts/blog/ssr-tips.
    /// Under /ssr were the pages without scripts, before the pages themselves had their text.
    /// </summary>
    public static string CanonicalPath(string path)
    {
        path = (path ?? "").TrimEnd('/');
        if (new PathString(path).StartsWithSegments("/" + LinkPreviewDefaults.SsrPath, out var page))
        {
            // /ssr/home is the home page too
            path = page == "/home" ? "" : page.Value;
        }

        return string.IsNullOrEmpty(path) ? "/" : path;
    }

    /// <summary>Where an old /ssr address redirects to: the same page of this host</summary>
    public static string FromSsr(HttpRequest request) =>
        // one slash at the start: with two a browser takes what follows for another host
        new PathString("/" + CanonicalPath(request.Path.Value).TrimStart('/')).ToUriComponent() + request.QueryString.ToUriComponent();
}
