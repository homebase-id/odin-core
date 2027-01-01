#nullable enable

using System;
using System.Collections.Generic;
using System.Text.Json;
using Odin.Core.Serialization;
using Odin.Services.Apps.Platform;

namespace Odin.Services.PublicPage.FreePage;

/// <summary>
/// A free page is the second kind of homepage (#2433): one HTML document with its CSS in it and files of its own, rather
/// than a template. The active one is a public file on the Homepage Config drive, named by the published theme.
/// </summary>
public static class FreePages
{
    /// <summary>The active page's file: unencrypted, readable by anyone</summary>
    public const int FileType = 7311;

    /// <summary>A picture or font of a page: of one the owner saved, and of the active one. None of them is a page itself.</summary>
    public const int SavedAssetFileType = 7312, AssetFileType = 7313;

    /// <summary>The payload that is the document</summary>
    public const string DocumentPayloadKey = "page_htm";

    /// <summary>
    /// The payload that lists the page's pictures and fonts, each a public file of its own on the same drive with its
    /// content in <see cref="FilePayloadKey"/>
    /// </summary>
    public const string FileListPayloadKey = "page_files";

    /// <summary>Well over what a page's list takes, which has at most 200 files as the apps save it</summary>
    public const int MaxFileListBytes = 256 * 1024;

    public const string FilePayloadKey = "dflt_key";

    /// <summary>What <c>data.site.kind</c> of the theme says for a free page</summary>
    public const string SiteKind = "page";

    /// <summary>The path all files of the Homepage Config drive are under, which is all a free page may load from</summary>
    public static readonly string FilesPath = $"/api/v2/drives/{HomePageApp.HomePageConfigDrive.Alias.Value}/files/";

    /// <summary>The files a page may show, from its list; null when that isn't one</summary>
    public static FreePageFiles? FilesOf(byte[] fileList)
    {
        ListedFile?[]? files;
        try
        {
            files = OdinSystemSerializer.Deserialize<ListedFile?[]>(fileList);
        }
        catch (JsonException)
        {
            return null;
        }

        if (files == null)
        {
            return null;
        }

        var addresses = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            // as a guid only: what the list says goes into the page
            if (!string.IsNullOrWhiteSpace(file?.Name) && Guid.TryParse(file.FileId, out var fileId))
            {
                addresses[file.Name] = $"{FilesPath}{fileId}/payload/{FilePayloadKey}";
            }
        }

        return new FreePageFiles(addresses);
    }

    private sealed record ListedFile(string? Name, string? FileId);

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
