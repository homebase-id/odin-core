#nullable enable
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Odin.Services.PublicPage.Sites;

/// <summary>
/// The element a page's text is in, and the site's own colours and fonts on it. The rest of its look is in the browser
/// app's stylesheet (odin-js public-app src/app/pageText.css), with Homebase's colours and font for a site without its own.
/// </summary>
internal static class PageTextLook
{
    private static readonly Regex Rgb = new(@"^[0-9]{1,3} [0-9]{1,3} [0-9]{1,3}\z", RegexOptions.CultureInvariant);

    /// <param name="text">The text; without any there is no element either</param>
    /// <param name="site">The site the page is of, for its fonts; null for any other page</param>
    internal static string Main(string? text, Site? site = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var font = site?.Font == null ? "" : $" data-font=\"{site.Font}\"";
        var headingFont = site?.HeadingFont == null ? "" : $" data-heading-font=\"{site.HeadingFont}\"";
        return $"<main id=\"page-text\"{font}{headingFont}>\n{text}</main>";
    }

    /// <summary>
    /// The colours of the homepage settings, as odin-js useTheme and siteColorVars read them: dark ones for a visitor who
    /// chose them on this site, which a script in the app's page looks up, or whose browser prefers them
    /// </summary>
    internal static string Colors(JsonElement settings)
    {
        if (!settings.TryGetProperty("colors", out var colors) || colors.ValueKind != JsonValueKind.Object ||
            SiteReader.String(colors, "id") == "default" ||
            !colors.TryGetProperty("light", out var light) || !colors.TryGetProperty("dark", out var dark))
        {
            return "";
        }

        return $"\n<style>:root{{{Variables(light)}}}:root[data-prefers-dark='1']{{{Variables(dark)}}}" +
               $"@media (prefers-color-scheme:dark){{:root:not([data-prefers-dark]){{{Variables(dark)}}}}}</style>\n";

        static string Variables(JsonElement row) => Variable(row, "page-background") + Variable(row, "foreground");
        static string Variable(JsonElement row, string name) =>
            SiteReader.String(row, name) is { } value && Rgb.IsMatch(value) ? $"--page-text-{name}:{value};" : "";
    }
}
