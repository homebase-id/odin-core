
using System;
using Microsoft.AspNetCore.Http;

namespace Odin.Services.PublicPage;

public static class SsrUrlHelper
{
    /// <summary>The URL of a page, for canonical and og:url: no query or trailing slash</summary>
    /// <param name="path">Its path when that isn't the one asked for</param>
    public static string CanonicalUrl(HttpRequest request, string path = null) =>
        new UriBuilder(request.Scheme, request.Host.Host) { Path = path ?? CanonicalPath(request.Path.Value) }.ToString();

    /// <summary>The path without a trailing slash: /posts/blog/ is /posts/blog</summary>
    public static string CanonicalPath(string path) => path?.TrimEnd('/') is { Length: > 0 } page ? page : "/";

    /// <summary>
    /// Where an old /ssr address redirects to: the same page of this host. Under /ssr were the pages without scripts, before
    /// the pages themselves had their text.
    /// </summary>
    public static string FromSsr(HttpRequest request)
    {
        request.Path.StartsWithSegments("/" + LinkPreviewDefaults.SsrPath, out var page);
        // one slash at the start: with two a browser takes what follows for another host
        page = "/" + CanonicalPath(page.Value).TrimStart('/');
        if (page == "/home")
        {
            page = "/";
        }

        return page.ToUriComponent() + request.QueryString.ToUriComponent();
    }
}
