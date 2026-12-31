#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Odin.Services.PublicPage.FreePage;

internal enum CssTokenType
{
    /// <summary>Text that is written as it stands: a space, an empty comment, or a number without its unit</summary>
    Plain,
    Ident,
    /// <summary>A name and its <c>(</c>; the <c>)</c> is a token of its own</summary>
    Function,
    AtKeyword,
    String,
    /// <summary>A whole <c>url(address)</c>, quoted or not. One with more in it than an address is a <see cref="Function"/></summary>
    Url,
    /// <summary>One character of any other kind, or <c>&lt;=</c>, or a <c>&lt;</c> with the space that keeps it from starting a tag</summary>
    Delim,
    /// <summary>A string or url that doesn't end as it should, or a backslash that escapes nothing</summary>
    Bad
}

/// <param name="Text">What the token says, its escapes decoded: a name without its <c>(</c> or <c>@</c></param>
internal readonly record struct CssToken(CssTokenType Type, string Text)
{
    /// <summary>What closes the bracket this token opens, or null when it opens none</summary>
    public string? Closer => Type == CssTokenType.Function ? ")"
        : Type != CssTokenType.Delim ? null
        : Text switch { "(" => ")", "[" => "]", "{" => "}", _ => null };
}

/// <summary>
/// CSS cut into tokens as a browser does it (CSS Syntax 3, section 4), and written again from what the tokens say.
/// Everything is decided on the decoded text, and nothing of the source is copied, so what is checked is what the
/// browser reads: <c>\75 rl(</c> is <c>url(</c> here too. What a browser takes for one token but no one looks into is
/// left in its parts (a colour's # and name, a number and its unit): written side by side they are the same again.
/// </summary>
internal static class CssTokenizer
{
    public static List<CssToken> Read(string css) => new Reader(css).ReadAll();

    /// <summary>Writes a token. No <c>&lt;</c> in it can start or end a tag, so no CSS ends its style element.</summary>
    public static void Write(StringBuilder output, CssToken token)
    {
        switch (token.Type)
        {
            case CssTokenType.Ident:
                WriteName(output, token.Text);
                break;
            case CssTokenType.Function:
                WriteName(output, token.Text);
                output.Append('(');
                break;
            case CssTokenType.AtKeyword:
                output.Append('@');
                WriteName(output, token.Text);
                break;
            case CssTokenType.String:
                WriteString(output, token.Text);
                break;
            case CssTokenType.Url:
                output.Append("url(");
                WriteString(output, token.Text);
                output.Append(')');
                break;
            default:
                output.Append(token.Text);
                break;
        }
    }

    private static void WriteName(StringBuilder output, string name)
    {
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            var startsAsNumber = char.IsAsciiDigit(c) && (i == 0 || (i == 1 && name[0] == '-'));
            if (IsNameChar(c) && !startsAsNumber && name != "-")
            {
                output.Append(c);
            }
            else
            {
                WriteEscaped(output, c);
            }
        }
    }

    private static void WriteString(StringBuilder output, string text)
    {
        output.Append('"');
        foreach (var c in text)
        {
            if (c is '"' or '\\' or '<' || c < ' ' || c == 0x7f)
            {
                WriteEscaped(output, c);
            }
            else
            {
                output.Append(c);
            }
        }

        output.Append('"');
    }

    private static void WriteEscaped(StringBuilder output, char c) =>
        output.Append('\\').Append(((int)c).ToString("x", CultureInfo.InvariantCulture)).Append(' ');

    private static bool IsNameStart(char c) => char.IsAsciiLetter(c) || c == '_' || c >= 0x80;
    private static bool IsNameChar(char c) => IsNameStart(c) || char.IsAsciiDigit(c) || c == '-';
    private static bool IsWhitespace(char c) => c is ' ' or '\t' or '\n';

    private sealed class Reader(string source)
    {
        private const char End = '\0';

        // Newlines as one character and no NUL, as the specification prepares its input
        private readonly string _css = source.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\f', '\n').Replace('\0', '�');
        private int _at;

        private char Peek(int ahead = 0) => _at + ahead < _css.Length ? _css[_at + ahead] : End;

        public List<CssToken> ReadAll()
        {
            var tokens = new List<CssToken>();
            while (_at < _css.Length)
            {
                tokens.Add(Next());
            }

            return tokens;
        }

        private CssToken Next()
        {
            var c = Peek();
            if (IsWhitespace(c))
            {
                SkipWhitespace();
                return new CssToken(CssTokenType.Plain, " ");
            }

            if (Starts("/*"))
            {
                // kept, empty: without it "ur/**/l(" would become a name it wasn't
                var end = _css.IndexOf("*/", _at + 2, StringComparison.Ordinal);
                _at = end < 0 ? _css.Length : end + 2;
                return new CssToken(CssTokenType.Plain, "/**/");
            }

            // The marks that once hid a style element from old browsers say nothing
            if (Starts("<!--") || Starts("-->"))
            {
                _at += c == '<' ? 4 : 3;
                return new CssToken(CssTokenType.Plain, "/**/");
            }

            if (c is '"' or '\'')
            {
                return ReadString(c);
            }

            if (StartsNumber())
            {
                return ReadNumber();
            }

            if (StartsIdent(0))
            {
                return ReadIdentLike();
            }

            _at++;
            switch (c)
            {
                case '@' when StartsIdent(0):
                    return new CssToken(CssTokenType.AtKeyword, ReadName());
                case '<' when Peek() == '=':
                    _at++;
                    return new CssToken(CssTokenType.Delim, "<=");
                case '<':
                    SkipWhitespace();
                    return new CssToken(CssTokenType.Delim, "< ");
                case '\\':
                    return new CssToken(CssTokenType.Bad, "\\");
                default:
                    return new CssToken(CssTokenType.Delim, c.ToString());
            }
        }

        private bool Starts(string text) => string.CompareOrdinal(_css, _at, text, 0, text.Length) == 0;

        private void SkipWhitespace()
        {
            while (_at < _css.Length && IsWhitespace(_css[_at]))
            {
                _at++;
            }
        }

        private bool StartsEscape(int ahead) => Peek(ahead) == '\\' && _at + ahead + 1 < _css.Length && Peek(ahead + 1) != '\n';

        private bool StartsIdent(int ahead)
        {
            var c = Peek(ahead);
            return c == '-'
                ? IsNameStart(Peek(ahead + 1)) || Peek(ahead + 1) == '-' || StartsEscape(ahead + 1)
                : IsNameStart(c) || StartsEscape(ahead);
        }

        private bool StartsNumber()
        {
            var at = Peek() is '+' or '-' ? 1 : 0;
            return char.IsAsciiDigit(Peek(at)) || (Peek(at) == '.' && char.IsAsciiDigit(Peek(at + 1)));
        }

        private CssToken ReadNumber()
        {
            var start = _at;
            if (Peek() is '+' or '-')
            {
                _at++;
            }

            SkipDigits();
            if (Peek() == '.' && char.IsAsciiDigit(Peek(1)))
            {
                _at++;
                SkipDigits();
            }

            if (Peek() is 'e' or 'E' &&
                (char.IsAsciiDigit(Peek(1)) || (Peek(1) is '+' or '-' && char.IsAsciiDigit(Peek(2)))))
            {
                _at += 2;
                SkipDigits();
            }

            return new CssToken(CssTokenType.Plain, _css[start.._at]);
        }

        private void SkipDigits()
        {
            while (char.IsAsciiDigit(Peek()))
            {
                _at++;
            }
        }

        private CssToken ReadIdentLike()
        {
            var name = ReadName();
            if (Peek() != '(')
            {
                return new CssToken(CssTokenType.Ident, name);
            }

            _at++;
            if (!name.Equals("url", StringComparison.OrdinalIgnoreCase))
            {
                return new CssToken(CssTokenType.Function, name);
            }

            SkipWhitespace();
            if (Peek() is not ('"' or '\''))
            {
                return ReadUrl();
            }

            var argument = _at;
            var address = ReadString(Peek());
            SkipWhitespace();
            if (address.Type == CssTokenType.String && Peek() == ')')
            {
                _at++;
                return new CssToken(CssTokenType.Url, address.Text);
            }

            _at = argument;
            return new CssToken(CssTokenType.Function, name);
        }

        private CssToken ReadUrl()
        {
            var address = new StringBuilder();
            while (_at < _css.Length)
            {
                var c = Peek();
                if (c == ')')
                {
                    _at++;
                    return new CssToken(CssTokenType.Url, address.ToString());
                }

                if (IsWhitespace(c))
                {
                    SkipWhitespace();
                    if (Peek() == ')')
                    {
                        continue;
                    }

                    break;
                }

                if (StartsEscape(0))
                {
                    ReadEscape(address);
                }
                else if (c is '"' or '\'' or '(' or '\\' || c < ' ' || c == 0x7f)
                {
                    break;
                }
                else
                {
                    address.Append(c);
                    _at++;
                }
            }

            // Not an address. The specification reads on to the ")", and so must we to agree on where it ends
            while (_at < _css.Length && Peek() != ')')
            {
                _at += StartsEscape(0) ? 2 : 1;
            }

            _at = Math.Min(_at + 1, _css.Length);
            return new CssToken(CssTokenType.Bad, "");
        }

        private CssToken ReadString(char quote)
        {
            var text = new StringBuilder();
            _at++;
            while (_at < _css.Length)
            {
                var c = Peek();
                if (c == quote)
                {
                    _at++;
                    return new CssToken(CssTokenType.String, text.ToString());
                }

                if (c == '\n')
                {
                    return new CssToken(CssTokenType.Bad, "");
                }

                if (c == '\\' && Peek(1) == '\n')
                {
                    _at += 2;
                }
                else if (StartsEscape(0))
                {
                    ReadEscape(text);
                }
                else
                {
                    text.Append(c);
                    _at++;
                }
            }

            return new CssToken(CssTokenType.Bad, "");
        }

        private string ReadName()
        {
            var name = new StringBuilder();
            while (_at < _css.Length)
            {
                if (IsNameChar(Peek()))
                {
                    name.Append(Peek());
                    _at++;
                }
                else if (StartsEscape(0))
                {
                    ReadEscape(name);
                }
                else
                {
                    break;
                }
            }

            return name.ToString();
        }

        private void ReadEscape(StringBuilder text)
        {
            _at++;
            var digits = 0;
            var code = 0;
            while (digits < 6 && char.IsAsciiHexDigit(Peek()))
            {
                code = code * 16 + Convert.ToInt32(Peek().ToString(), 16);
                digits++;
                _at++;
            }

            if (digits == 0)
            {
                text.Append(Peek());
                _at++;
                return;
            }

            if (IsWhitespace(Peek()))
            {
                _at++;
            }

            text.Append(Rune.IsValid(code) && code != 0 ? new Rune(code).ToString() : "�");
        }
    }
}
