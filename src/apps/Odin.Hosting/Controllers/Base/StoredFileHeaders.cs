#nullable enable
using System;
using Microsoft.AspNetCore.Http;

namespace Odin.Hosting.Controllers.Base;

/// <summary>
/// The headers for content whose type its uploader chose. It is sent from the identity's own address, so a browser may
/// show it, but must never run anything in it.
/// </summary>
public static class StoredFileHeaders
{
    /// <summary>
    /// For what a browser opens as a document: no script, no request, an origin of its own. A picture inside a page
    /// looks the same with it.
    /// </summary>
    public const string DocumentPolicy =
        "sandbox; default-src 'none'; img-src data:; font-src data:; style-src 'unsafe-inline'";

    public static void Apply(HttpResponse response, string? contentType)
    {
        response.Headers.XContentTypeOptions = "nosniff";
        if (MayOpenAsDocument(contentType))
        {
            response.Headers.ContentSecurityPolicy = DocumentPolicy;
        }
    }

    /// <summary>
    /// True for every type that isn't known to be harmless. A PDF is left out: browsers refuse to show a sandboxed one.
    /// </summary>
    public static bool MayOpenAsDocument(string? contentType)
    {
        // A browser reads the last type of a list
        if (string.IsNullOrWhiteSpace(contentType) || contentType.Contains(','))
        {
            return true;
        }

        var type = contentType.Split(';')[0].Trim().ToLowerInvariant();
        if (type.Contains("xml", StringComparison.Ordinal))
        {
            return true;
        }

        return !(type.StartsWith("image/", StringComparison.Ordinal)
                 || type.StartsWith("audio/", StringComparison.Ordinal)
                 || type.StartsWith("video/", StringComparison.Ordinal)
                 || type is "application/octet-stream" or "application/json" or "application/pdf");
    }
}
