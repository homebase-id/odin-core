#nullable enable

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Text;

namespace Odin.Services.PublicPage.FreePage;

/// <summary>
/// Cleans the CSS of a free page (see <see cref="FreePageCleaner"/>): what it writes loads nothing but the page's own
/// files, and pictures or fonts written into the CSS itself. It goes by the tokens alone, wherever they stand. Only the
/// at-rules, functions and characters listed here pass, so a new way to name an address doesn't.
/// </summary>
/// <remarks>
/// What doesn't pass is replaced by <c>@dropped</c> or <c>dropped()</c>, which a browser doesn't know: it leaves out the
/// rule or declaration it stands in, and reads on where it would have. Both pass, so a clean page stays as it is.
/// </remarks>
/// <param name="files">The addresses the page may load</param>
/// <param name="dropped">Told what is left out, for the log</param>
internal sealed class CssCleaner(FreePageFiles files, Action<string> dropped)
{
    private static readonly FrozenSet<string> AtRules = FreePageCleaner.Set(
        "media supports container layer scope starting-style keyframes -webkit-keyframes font-face page property counter-style dropped");

    // None of these takes an address as a plain string, as src(), image() and filter() do
    private static readonly FrozenSet<string> Functions = FreePageCleaner.Set(
        // numbers and lengths
        "calc min max clamp round mod rem sin cos tan asin acos atan atan2 pow sqrt hypot log exp abs sign " +
        "calc-size progress sibling-index sibling-count minmax repeat fit-content anchor anchor-size env var attr " +
        "counter counters symbols " +
        // colours
        "rgb rgba hsl hsla hwb lab lch oklab oklch color color-mix light-dark contrast-color palette-mix " +
        // pictures
        "image-set -webkit-image-set cross-fade -webkit-cross-fade " +
        "linear-gradient radial-gradient conic-gradient repeating-linear-gradient repeating-radial-gradient " +
        "repeating-conic-gradient -webkit-linear-gradient -webkit-radial-gradient -webkit-repeating-linear-gradient " +
        "-webkit-repeating-radial-gradient " +
        // transforms, filters, shapes and easing
        "matrix matrix3d perspective rotate rotate3d rotatex rotatey rotatez scale scale3d scalex scaley scalez skew " +
        "skewx skewy translate translate3d translatex translatey translatez " +
        "blur brightness contrast drop-shadow grayscale hue-rotate invert opacity saturate sepia " +
        "circle ellipse inset path polygon ray rect shape superellipse xywh " +
        "cubic-bezier linear steps scroll view " +
        // fonts
        "format local tech stylistic styleset character-variant swash ornaments annotation " +
        // selectors and conditions
        "is where not has matches -webkit-any -moz-any host host-context slotted part state dir lang " +
        "nth-child nth-last-child nth-of-type nth-last-of-type nth-col nth-last-col " +
        "selector style scroll-state font-tech font-format dropped");

    private static readonly FrozenSet<string> ImageSets = FreePageCleaner.Set("image-set -webkit-image-set");

    private const string Delims = "{}()[]:;,.#+-*/%=<>!~|^$?&";

    /// <summary>A stylesheet, the declarations of a style attribute, or a single value</summary>
    public string Clean(string css)
    {
        var output = new StringBuilder(css.Length);

        // Every bracket that is open. As in a browser only its own kind closes one
        var open = new Stack<(string Closer, bool IsImageSet)>();

        // The brackets around a function that is left out, while in it
        int? leftOutAt = null;

        foreach (var token in CssTokenizer.Read(css))
        {
            var inImageSet = open.Count > 0 && open.Peek().IsImageSet;
            if (token.Closer != null)
            {
                open.Push((token.Closer, token.Type == CssTokenType.Function ? ImageSets.Contains(token.Text) : inImageSet));
            }
            else if (token.Type == CssTokenType.Delim && open.Count > 0 && token.Text == open.Peek().Closer)
            {
                open.Pop();
            }

            if (leftOutAt != null)
            {
                if (open.Count == leftOutAt)
                {
                    leftOutAt = null;
                }

                continue;
            }

            CssToken? kept = token.Type switch
            {
                CssTokenType.AtKeyword => AtRules.Contains(token.Text) ? token : null,
                // In a set of images a plain string is an address, and any function but type() could bring one in
                CssTokenType.Function => (inImageSet ? token.Text is "type" or "dropped" : Functions.Contains(token.Text)) ? token : null,
                CssTokenType.String when !inImageSet => token,
                CssTokenType.String or CssTokenType.Url =>
                    files.CssAddress(token.Text) is { } address ? new CssToken(CssTokenType.Url, address) : null,
                CssTokenType.Delim => Delims.Contains(token.Text[0]) ? token : null,
                CssTokenType.Bad => null,
                _ => token
            };

            if (kept is { } written)
            {
                CssTokenizer.Write(output, written);
                continue;
            }

            dropped($"css {token.Type} {token.Text}");
            // apart from a name before it, which would become part of this one
            output.Append(token.Type == CssTokenType.AtKeyword ? "@dropped" : "/**/dropped()");
            if (token.Type == CssTokenType.Function)
            {
                leftOutAt = open.Count - 1;
            }
        }

        return output.ToString();
    }
}
