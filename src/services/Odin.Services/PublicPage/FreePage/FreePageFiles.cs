#nullable enable

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Odin.Services.PublicPage.FreePage;

/// <summary>
/// The files of a free page, by the name the page calls them (<c>images/cow.jpg</c>, also written
/// <c>./images/cow.jpg</c>), and which addresses a browser may load for it: those files, and no others.
/// </summary>
/// <param name="addresses">Name to address, the address a path on the identity's own host</param>
/// <remarks>
/// No address here has a fragment, but for a part of the page itself. Firefox opens an svg that is named with one, such
/// as <c>filter: url(a.svg#blur)</c>, as a document of its own, and that document loads whatever its CSS names, past
/// the page's content policy. Without a fragment the same svg is a picture, which loads nothing.
/// </remarks>
public sealed partial class FreePageFiles(IReadOnlyDictionary<string, string> addresses)
{
    /// <summary>For an svg written into an address: it can name its own parts only, not a file or yet another address</summary>
    internal static readonly FreePageFiles InsideAnAddress = new(new Dictionary<string, string>());

    /// <summary>
    /// The address of the file the page calls <paramref name="name"/>, or null. What follows the name is left out: a
    /// <c>?v=2</c> says nothing here, and for a <c>#part</c> see above.
    /// </summary>
    public string? Find(string name)
    {
        name = AsTheBrowserReads(name).Split('?', '#')[0];
        return Lookup(name) ?? (name.Contains('%') ? Lookup(Uri.UnescapeDataString(name)) : null);
    }

    /// <summary>
    /// What a <c>url()</c> may say: one of the files, a picture or font written into the CSS, or a part of the page
    /// itself (<c>#shadow</c>, an svg's own filter); null for any other
    /// </summary>
    public string? CssAddress(string address)
    {
        address = AsTheBrowserReads(address);
        return address.StartsWith('#') ? address
            : this == InsideAnAddress ? null
            : address.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? DataAddress(address)
            : Find(address);
    }

    /// <summary>A picture or font written into the address, without its fragment; an svg only when it is clean itself</summary>
    private static string? DataAddress(string address)
    {
        address = address.Split('#')[0];
        var data = PictureOrFont().Match(address);
        if (!data.Success || !data.Groups["svg"].Success)
        {
            return data.Success ? address : null;
        }

        try
        {
            var svg = Uri.UnescapeDataString(address[data.Length..]);
            if (data.Groups["base64"].Success)
            {
                svg = svg.Replace(" ", "").TrimEnd('=');
                svg = StrictUtf8.GetString(Convert.FromBase64String(svg.PadRight((svg.Length + 3) / 4 * 4, '=')));
            }

            return FreePageCleaner.IsCleanSvg(svg.TrimStart('\ufeff')) ? address : null;
        }
        catch (Exception e) when (e is FormatException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    // No other type that ends in +xml: it is a document like an svg. No other charset: it could hide what the text says
    [GeneratedRegex(@"^data:(image/(?<svg>svg\+xml)|(image|font)/[a-z0-9.-]+)(;(charset=)?utf-?8)*(?<base64>;base64)?,", RegexOptions.IgnoreCase)]
    private static partial Regex PictureOrFont();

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
