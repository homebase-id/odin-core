#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Frozen;
using System.Text;

namespace Odin.Services.PublicPage.FreePage;

/// <summary>
/// Cleans the CSS of a free page (see <see cref="FreePageCleaner"/>): what it writes loads nothing but the page's own
/// files and pictures or fonts written into the CSS itself. Only the at-rules and functions listed here pass, so a new
/// way to name an address doesn't. A declaration, or a rule whose head can't be told, is dropped whole.
/// </summary>
/// <param name="files">The addresses the page may load</param>
/// <param name="dropped">Told what is left out, for the log</param>
internal sealed class CssCleaner(FreePageFiles files, Action<string> dropped)
{
    // A browser gives up on deeper nesting too; real CSS has three or four levels
    private const int MaxDepth = 16;

    // An at-rule that holds rules
    private static readonly FrozenSet<string> GroupRules = Set(
        "media supports container layer scope starting-style");

    private static readonly FrozenSet<string> KeyframesRules = Set("keyframes -webkit-keyframes");

    // An at-rule that holds declarations
    private static readonly FrozenSet<string> DescriptorRules = Set("font-face page property counter-style");

    // Functions of a value that load nothing. The ones that take an address (url, image-set, cross-fade) are read for
    // it; src(), image(), element(), paint() and whatever comes next aren't here
    private static readonly FrozenSet<string> ValueFunctions = Set(
        // numbers and lengths
        "calc min max clamp round mod rem sin cos tan asin acos atan atan2 pow sqrt hypot log exp abs sign " +
        "calc-size progress sibling-index sibling-count minmax repeat fit-content anchor anchor-size env var attr counter counters symbols " +
        // colours
        "rgb rgba hsl hsla hwb lab lch oklab oklch color color-mix light-dark contrast-color palette-mix " +
        // gradients
        "linear-gradient radial-gradient conic-gradient repeating-linear-gradient repeating-radial-gradient " +
        "repeating-conic-gradient -webkit-linear-gradient -webkit-radial-gradient -webkit-repeating-linear-gradient " +
        "-webkit-repeating-radial-gradient cross-fade -webkit-cross-fade " +
        // transforms, filters, shapes and easing
        "matrix matrix3d perspective rotate rotate3d rotatex rotatey rotatez scale scale3d scalex scaley scalez skew " +
        "skewx skewy translate translate3d translatex translatey translatez " +
        "blur brightness contrast drop-shadow grayscale hue-rotate invert opacity saturate sepia " +
        "circle ellipse inset path polygon ray rect shape superellipse xywh " +
        "cubic-bezier linear steps scroll view " +
        // fonts
        "format local tech stylistic styleset character-variant swash ornaments annotation");

    private static readonly FrozenSet<string> ImageSetFunctions = Set("image-set -webkit-image-set");

    // What a set of images may hold: a variable could bring in an address as a plain string
    private static readonly FrozenSet<string> InsideImageSet = Set("url type calc");

    // Functions of a selector or a condition
    private static readonly FrozenSet<string> PreludeFunctions = Set(
        "is where not has matches -webkit-any -moz-any host host-context slotted part state dir lang " +
        "nth-child nth-last-child nth-of-type nth-last-of-type nth-col nth-last-col " +
        "selector style scroll-state font-tech font-format");

    // Named an address to run or load a behaviour from, in browsers long gone
    private static readonly FrozenSet<string> BarredProperties = Set("behavior -ms-behavior -moz-binding");

    private const string ValueDelims = "+-*/.#!%=~|^$?";
    private const string PreludeDelims = "+-*/.#!%=~|^$>&<";

    /// <summary>The text of a style element</summary>
    public string CleanStylesheet(string css)
    {
        var sheet = new Sheet(css);
        var output = new StringBuilder(css.Length);
        WriteRules(sheet, 0, sheet.Tokens.Count, output, inRule: false, depth: 0);
        return output.ToString();
    }

    /// <summary>The text of a style attribute</summary>
    public string CleanDeclarations(string css)
    {
        var sheet = new Sheet(css);
        var output = new StringBuilder(css.Length);
        for (var at = 0; at < sheet.Tokens.Count;)
        {
            var end = sheet.Find(at, sheet.Tokens.Count, ';');
            WriteDeclaration(sheet, at, end, output);
            at = end + 1;
        }

        return output.ToString();
    }

    /// <summary>One value on its own, as an svg attribute has it; null when it isn't one to keep</summary>
    public string? CleanValue(string css)
    {
        var sheet = new Sheet(css);
        var output = new StringBuilder(css.Length);
        return TryWriteValue(sheet, 0, sheet.Tokens.Count, output) ? output.ToString() : null;
    }

    /// <param name="inRule">Inside a rule with a selector, where declarations and nested rules are mixed</param>
    private void WriteRules(Sheet sheet, int at, int end, StringBuilder output, bool inRule, int depth)
    {
        while (at < end)
        {
            var token = sheet.Tokens[at];
            if (token.Type is CssTokenType.Whitespace or CssTokenType.Comment || token.Is(';') && inRule)
            {
                at++;
                continue;
            }

            if (token.Type == CssTokenType.AtKeyword)
            {
                at = WriteAtRule(sheet, at, end, output, inRule, depth);
                continue;
            }

            if (inRule)
            {
                var first = sheet.Find(at, end, ';', '{');
                var isRule = first < end && sheet.Tokens[first].Is('{') && !IsCustomProperty(token);
                if (!isRule)
                {
                    var semicolon = sheet.Find(first, end, ';');
                    WriteDeclaration(sheet, at, semicolon, output);
                    at = semicolon + 1;
                    continue;
                }
            }

            var block = sheet.Find(at, end, '{');
            if (block == end)
            {
                dropped("css without a block");
                return;
            }

            var blockEnd = sheet.EndOf(block, end);
            var rule = new StringBuilder();
            if (TryWritePrelude(sheet, at, block, rule) && depth < MaxDepth)
            {
                output.Append(rule).Append('{');
                WriteRules(sheet, block + 1, blockEnd, output, inRule: true, depth + 1);
                output.Append('}').Append('\n');
            }
            else
            {
                dropped("css rule");
            }

            at = blockEnd + 1;
        }
    }

    /// <returns>Where the next rule starts</returns>
    private int WriteAtRule(Sheet sheet, int at, int end, StringBuilder output, bool inRule, int depth)
    {
        var name = sheet.Tokens[at].Text.ToLowerInvariant();
        var preludeEnd = sheet.Find(at, end, ';', '{');
        var hasBlock = preludeEnd < end && sheet.Tokens[preludeEnd].Is('{');
        var ruleEnd = hasBlock ? sheet.EndOf(preludeEnd, end) : preludeEnd;

        var isGroup = GroupRules.Contains(name);
        var isKept = hasBlock
            ? isGroup || KeyframesRules.Contains(name) || DescriptorRules.Contains(name)
            : name == "layer";

        var rule = new StringBuilder().Append('@').Append(name);
        if (!isKept || depth >= MaxDepth || !TryWritePrelude(sheet, at + 1, preludeEnd, rule))
        {
            if (name != "charset")
            {
                dropped($"css @{name}");
            }

            return ruleEnd + 1;
        }

        output.Append(rule);
        if (!hasBlock)
        {
            output.Append(";\n");
            return ruleEnd + 1;
        }

        output.Append('{');
        WriteRules(sheet, preludeEnd + 1, ruleEnd, output, inRule: isGroup ? inRule : DescriptorRules.Contains(name), depth + 1);
        output.Append("}\n");
        return ruleEnd + 1;
    }

    private static bool IsCustomProperty(CssToken token) =>
        token.Type == CssTokenType.Ident && token.Text.StartsWith("--", StringComparison.Ordinal);

    /// <summary>A selector, or what stands between an at-rule's name and its block</summary>
    private static bool TryWritePrelude(Sheet sheet, int at, int end, StringBuilder output)
    {
        for (; at < end; at++)
        {
            var token = sheet.Tokens[at];
            var isKept = token.Type switch
            {
                CssTokenType.Bad or CssTokenType.Url or CssTokenType.AtKeyword => false,
                CssTokenType.Function => sheet.IsMatched(at, end) &&
                                         (PreludeFunctions.Contains(token.Text) || ValueFunctions.Contains(token.Text)),
                CssTokenType.Delim => PreludeDelims.Contains(token.Text[0]),
                CssTokenType.Punctuation => !token.Is(';') && !token.Is('{') && !token.Is('}') && sheet.IsMatched(at, end),
                _ => true
            };
            if (!isKept)
            {
                return false;
            }

            CssTokenizer.Write(output, token);
        }

        return true;
    }

    private void WriteDeclaration(Sheet sheet, int at, int end, StringBuilder output)
    {
        at = sheet.SkipBlank(at, end);
        if (at >= end)
        {
            return;
        }

        var name = sheet.Tokens[at];
        var colon = sheet.SkipBlank(at + 1, end);
        if (name.Type != CssTokenType.Ident || colon >= end || !sheet.Tokens[colon].Is(':') || BarredProperties.Contains(name.Text))
        {
            dropped("css declaration");
            return;
        }

        var declaration = new StringBuilder();
        CssTokenizer.Write(declaration, name);
        declaration.Append(':');
        if (TryWriteValue(sheet, colon + 1, end, declaration))
        {
            output.Append(declaration).Append(';');
        }
    }

    private bool TryWriteValue(Sheet sheet, int at, int end, StringBuilder output)
    {
        // Every bracket that is open; for a function, what may be in it
        var open = new Stack<bool>();
        for (; at < end; at++)
        {
            var token = sheet.Tokens[at];
            var inImageSet = open.Count > 0 && open.Peek();
            switch (token.Type)
            {
                case CssTokenType.Bad or CssTokenType.AtKeyword:
                    dropped("css value that can't be read");
                    return false;

                case CssTokenType.Url:
                    if (!TryWriteAddress(token.Text, output))
                    {
                        return false;
                    }

                    continue;

                case CssTokenType.String when inImageSet:
                    // In a set of images a plain string is an address
                    if (!TryWriteAddress(token.Text, output))
                    {
                        return false;
                    }

                    continue;

                case CssTokenType.Function when token.Text.Equals("url", StringComparison.OrdinalIgnoreCase):
                    // The address, and nothing else: what could follow it are settings for the request
                    var address = sheet.SkipBlank(at + 1, end);
                    var close = sheet.SkipBlank(address + 1, end);
                    if (close >= end || sheet.Tokens[address].Type != CssTokenType.String || !sheet.Tokens[close].Is(')'))
                    {
                        dropped("css url() that can't be read");
                        return false;
                    }

                    if (!TryWriteAddress(sheet.Tokens[address].Text, output))
                    {
                        return false;
                    }

                    at = close;
                    continue;

                case CssTokenType.Function:
                    var isImageSet = ImageSetFunctions.Contains(token.Text);
                    var isKept = inImageSet
                        ? InsideImageSet.Contains(token.Text)
                        : isImageSet || ValueFunctions.Contains(token.Text);
                    if (!isKept || !sheet.IsMatched(at, end))
                    {
                        dropped($"css {token.Text}()");
                        return false;
                    }

                    open.Push(isImageSet);
                    break;

                case CssTokenType.Punctuation:
                    if (token.Is(';') || token.Is('{') || token.Is('}') || !sheet.IsMatched(at, end))
                    {
                        dropped("css value that can't be read");
                        return false;
                    }

                    if (token.Is('(') || token.Is('['))
                    {
                        // brackets in a set of images change nothing about what a string in them is
                        open.Push(inImageSet);
                    }
                    else if (token.Is(')') || token.Is(']'))
                    {
                        open.Pop();
                    }

                    break;

                case CssTokenType.Delim when !ValueDelims.Contains(token.Text[0]):
                    dropped("css value that can't be read");
                    return false;
            }

            CssTokenizer.Write(output, token);
        }

        return true;
    }

    private bool TryWriteAddress(string address, StringBuilder output)
    {
        var kept = files.CssAddress(address);
        if (kept == null)
        {
            dropped($"css address {address}");
            return false;
        }

        CssTokenizer.Write(output, new CssToken(CssTokenType.Url, kept));
        return true;
    }

    private static FrozenSet<string> Set(string names) =>
        names.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The tokens of a text, with every bracket's other end</summary>
    private sealed class Sheet
    {
        private const int Unmatched = -1;
        private readonly int[] _match;

        public List<CssToken> Tokens { get; }

        public Sheet(string css)
        {
            Tokens = CssTokenizer.Read(css);
            _match = new int[Tokens.Count];

            // As the specification nests: only its own kind closes a bracket, and any other inside it closes nothing
            var open = new Stack<int>();
            for (var i = 0; i < Tokens.Count; i++)
            {
                var token = Tokens[i];
                _match[i] = Unmatched;
                if (Closer(token) != '\0')
                {
                    open.Push(i);
                }
                else if (open.Count > 0 && token.Type == CssTokenType.Punctuation && token.Is(Closer(Tokens[open.Peek()])))
                {
                    var start = open.Pop();
                    _match[start] = i;
                    _match[i] = start;
                }
            }
        }

        private static char Closer(CssToken token) =>
            token.Type == CssTokenType.Function || token.Is('(') ? ')' : token.Is('[') ? ']' : token.Is('{') ? '}' : '\0';

        /// <summary>The first of the marks that isn't inside brackets opened after <paramref name="at"/>, or <paramref name="end"/></summary>
        public int Find(int at, int end, char mark, char orMark = '\0')
        {
            while (at < end && !Tokens[at].Is(mark) && !Tokens[at].Is(orMark))
            {
                at = Closer(Tokens[at]) == '\0' ? at + 1 : EndOf(at, end) + 1;
            }

            return Math.Min(at, end);
        }

        /// <summary>Where the bracket at <paramref name="at"/> closes; one that never does holds all the rest</summary>
        public int EndOf(int at, int end) => _match[at] == Unmatched ? end : Math.Min(_match[at], end);

        /// <summary>Whether the token is no bracket, or one whose other end is before <paramref name="end"/></summary>
        public bool IsMatched(int at, int end)
        {
            var token = Tokens[at];
            var isBracket = Closer(token) != '\0' || token.Is(')') || token.Is(']') || token.Is('}');
            return !isBracket || (_match[at] != Unmatched && _match[at] < end);
        }

        public int SkipBlank(int at, int end)
        {
            while (at < end && Tokens[at].Type is CssTokenType.Whitespace or CssTokenType.Comment)
            {
                at++;
            }

            return at;
        }
    }
}
