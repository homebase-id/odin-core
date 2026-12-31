#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace Odin.Services.PublicPage.FreePage;

/// <summary>
/// The files of a free page, by the name the page calls them (<c>images/cow.jpg</c>, also written
/// <c>./images/cow.jpg</c>), and which addresses a browser may load for it: those files, and no others.
/// </summary>
/// <param name="addresses">Name to address, the address a path on the identity's own host</param>
public sealed class FreePageFiles(IReadOnlyDictionary<string, string> addresses)
{
    private static readonly string[] CssDataTypes = ["data:image/", "data:font/"];

    /// <summary>The address of the file the page calls <paramref name="name"/>, or null</summary>
    public string? Find(string name)
    {
        name = AsTheBrowserReads(name);
        return Lookup(name) ?? (name.Contains('%') ? Lookup(Uri.UnescapeDataString(name)) : null);
    }

    /// <summary>
    /// What a <c>url()</c> may say: one of the files, a picture or font written into the CSS, or a part of the page
    /// itself (<c>#shadow</c>, an svg's own filter); null for any other
    /// </summary>
    public string? CssAddress(string address)
    {
        address = AsTheBrowserReads(address);
        if (address.StartsWith('#') || CssDataTypes.Any(t => address.StartsWith(t, StringComparison.OrdinalIgnoreCase)))
        {
            return address;
        }

        return Find(address);
    }

    /// <summary>An address as a browser reads it: without the tabs and newlines in it, or the control characters around it</summary>
    internal static string AsTheBrowserReads(string address)
    {
        var start = 0;
        var end = address.Length;
        while (start < end && address[start] <= ' ') start++;
        while (end > start && address[end - 1] <= ' ') end--;
        return address[start..end].Replace("\t", "").Replace("\n", "").Replace("\r", "");
    }

    private string? Lookup(string name) =>
        addresses.GetValueOrDefault(name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name);
}
