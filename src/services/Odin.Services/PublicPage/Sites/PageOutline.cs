#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Odin.Services.PublicPage.Sites;

/// <summary>A link in the menu of the homepage</summary>
internal sealed record MenuItem(string Title, string Href);

/// <summary>The blocks of the page at an address: of the active site when it has one there, else of the older layout</summary>
/// <param name="Key">One for each page, whichever of its addresses was asked for</param>
/// <param name="Site">The site the page is of, or null for an older layout</param>
internal sealed record PageOutline(string Key, IReadOnlyList<SiteBlock> Blocks, IReadOnlyList<MenuItem> Menu, Site? Site)
{
    /// <summary>
    /// The addresses to index, each once: the site's home page is at /, also when it has an address of its own. A channel
    /// and a post have theirs besides these.
    /// </summary>
    internal static IEnumerable<string> IndexedPaths(Site? site) => OlderLayouts.Paths.Concat(
        (site?.Pages ?? []).Where(page => page.Address != site!.Home).Select(page => $"/{page.Address}")).Distinct();

    /// <param name="settings">The homepage settings</param>
    /// <param name="site">The active site, when it is one in the block format</param>
    /// <param name="path">The address, without a trailing slash</param>
    /// <returns>Null at an address that has no page</returns>
    internal static PageOutline? At(JsonElement settings, Site? site, string path)
    {
        if (site?.PageAt(path) is { } page)
        {
            return new PageOutline($"site:{page.Address}", [.. site.Top, .. page.Blocks],
                site.Pages.Select(p => new MenuItem(p.Title, p.Address == site.Home ? "/" : $"/{p.Address}")).ToList(), site);
        }

        if (!OlderLayouts.Paths.Contains(path, StringComparer.OrdinalIgnoreCase)) return null;

        var (blocks, menu) = OlderLayouts.At(settings, path);
        return new PageOutline($"older:{path.ToLowerInvariant()}", blocks, menu, null);
    }

    /// <summary>Whether one of these blocks is on the page, in a container or not</summary>
    internal bool Has(params string[] kinds) => Has(Blocks, kinds);

    private static bool Has(IEnumerable<SiteBlock> blocks, string[] kinds) =>
        blocks.Any(block => kinds.Contains(block.Kind) || Has(block.Blocks, kinds));
}
