#nullable enable

using System;
using System.Collections.Generic;
using Odin.Services.Apps.Platform;
using Odin.Services.Drives.DriveCore.Storage;

namespace Odin.Services.PublicPage.FreePage;

/// <summary>
/// A free page is the second kind of homepage (#2433): one HTML document with its CSS in it and files of its own, rather
/// than a template. The active one is a public file on the Homepage Config drive, named by the published theme.
/// </summary>
public static class FreePages
{
    /// <summary>The active page's file: unencrypted, readable by anyone</summary>
    public const int FileType = 7311;

    /// <summary>
    /// The payload that is the document. Every other payload is a file of the page, with the name the page calls it as
    /// its <see cref="PayloadDescriptor.DescriptorContent"/>.
    /// </summary>
    public const string DocumentPayloadKey = "page_htm";

    /// <summary>What <c>data.site.kind</c> of the theme says for a free page</summary>
    public const string SiteKind = "page";

    /// <summary>The path all files of the Homepage Config drive are under, which is all a free page may load from</summary>
    public static readonly string FilesPath = $"/api/v2/drives/{HomePageApp.HomePageConfigDrive.Alias.Value}/files/";

    /// <summary>The files a page may show, by name</summary>
    public static FreePageFiles FilesOf(Guid fileId, IEnumerable<PayloadDescriptor> payloads)
    {
        var addresses = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var payload in payloads)
        {
            if (!payload.KeyEquals(DocumentPayloadKey) && !string.IsNullOrWhiteSpace(payload.DescriptorContent))
            {
                addresses[payload.DescriptorContent] = $"{FilesPath}{fileId}/payload/{payload.Key}";
            }
        }

        return new FreePageFiles(addresses);
    }

    /// <summary>
    /// The policy a free page is sent with, a second wall beside the cleaning. No script, form, frame or plugin runs, and
    /// pictures and fonts come from the page's own drive only. What it doesn't reach is an svg that Firefox opens as a
    /// document of its own: that one is up to the cleaning (<see cref="FreePageFiles"/>). Links and downloads work when
    /// a visitor clicks them, and what they open isn't held by the policy.
    /// </summary>
    /// <param name="host">The scheme and host the page is asked for at, such as <c>https://frodo.dotyou.cloud</c></param>
    public static string ContentSecurityPolicy(string host) =>
        "sandbox allow-same-origin allow-popups allow-popups-to-escape-sandbox allow-downloads; default-src 'none'; " +
        $"img-src {host}{FilesPath} data:; font-src {host}{FilesPath} data:; style-src 'unsafe-inline'; " +
        "form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
}
