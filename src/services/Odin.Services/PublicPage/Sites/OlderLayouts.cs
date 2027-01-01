#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using static Odin.Services.PublicPage.Sites.SiteReader;

namespace Odin.Services.PublicPage.Sites;

/// <summary>
/// What the homepage shows at its five addresses when it isn't a site in the block format: odin-js public-app
/// templates/Home/Home.tsx, as the same blocks
/// </summary>
internal static class OlderLayouts
{
    internal static readonly string[] Paths = ["/", "/about", "/links", "/posts", "/connections"];

    private static readonly string[] DefaultTabs = ["Posts", "Links", "About", "Connections"];

    private static readonly SiteBlock Name = new("name") { Level = "title" };
    private static readonly SiteBlock Status = new("status");
    private static readonly SiteBlock OwnLinks = new("links") { Include = ["own"] };
    private static readonly SiteBlock AllLinks = new("links") { Include = ["own", "social"] };
    private static readonly SiteBlock Channels = new("channels") { Look = "cards" };
    private static readonly SiteBlock Connections = new("connections") { Include = ["connections", "following"] };
    private static readonly SiteBlock[] About =
        [new("bio") { Include = ["summary", "full"] }, new("experience") { Look = "cards" }];

    /// <param name="settings">The homepage settings</param>
    /// <param name="path">One of <see cref="Paths"/>, as it was asked for</param>
    /// <returns>The blocks, and the links of the tabs when there are any</returns>
    internal static (List<SiteBlock> Blocks, List<MenuItem> Menu) At(JsonElement settings, string path)
    {
        switch (String(settings, "themeId"))
        {
            case "222":
                return WithTabs(settings, path, [Name, Status], [new("channels") { Look = "list" }, new("posts") { Look = "list" }]);
            case "333":
                return WithTabs(settings, path, [Name, Status, OwnLinks], [new("posts") { Look = "titles" }]);
            case "444":
                return ([Name, Status, AllLinks], []);
            default:
                var tagLine = String(settings, "tagLine");
                return ([
                    Name, .. string.IsNullOrWhiteSpace(tagLine) ? [] : new[] { new SiteBlock("heading") { Text = tagLine, Level = "small" } },
                    new("text") { From = "about" }, Channels, OwnLinks
                ], []);
        }
    }

    private static (List<SiteBlock>, List<MenuItem>) WithTabs(JsonElement settings, string path, SiteBlock[] top, SiteBlock[] posts)
    {
        if (settings.TryGetProperty("tabs", out _) && String(settings, "tabs") != "true")
        {
            return ([.. top, .. About, AllLinks, Channels, Connections], []);
        }

        var order = settings.TryGetProperty("tabsOrder", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(StringOf).OfType<string>().ToArray()
            : DefaultTabs;

        // an address in capitals has the layout, and none of its tabs
        SiteBlock[] active = path switch
        {
            "/" or "/posts" => posts,
            "/about" => About,
            "/links" => [AllLinks],
            "/connections" => [Connections],
            _ => []
        };
        return ([.. top, new("menu"), .. active], order.Select(tab => new MenuItem(tab, $"/{tab.ToLowerInvariant()}")).ToList());
    }
}
