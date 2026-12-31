#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Odin.Services.PublicPage.FreePage;

internal enum CssTokenType
{
    Whitespace,
    Comment,
    Ident,
    /// <summary>A name and its <c>(</c>; the <c>)</c> is a <see cref="Punctuation"/> of its own</summary>
    Function,
    AtKeyword,
    Hash,
    String,
    /// <summary>An unquoted <c>url(address)</c>, whole; a quoted one is a <see cref="Function"/></summary>
    Url,
    /// <summary>A number with its unit or <c>%</c>, if any</summary>
    Number,
    /// <summary>One of <c>: ; , ( ) [ ] { }</c></summary>
    Punctuation,
    /// <summary>Any other single character</summary>
    Delim,
    /// <summary>A string or url that doesn't end as it should, or a backslash that escapes nothing</summary>
    Bad
}

/// <param name="Text">What the token says, its escapes decoded: a name without its <c>(</c>, <c>@</c> or <c>#</c></param>
/// <param name="Unit">A number's unit, or empty</param>
/// <param name="IsId">For a hash: one that can be an id, rather than a colour such as <c>#123</c></param>
internal readonly record struct CssToken(CssTokenType Type, string Text, string Unit = "", bool IsId = false)
{
    public bool Is(char c) => Type is CssTokenType.Punctuation or CssTokenType.Delim && Text.Length == 1 && Text[0] == c;
}

/// <summary>
/// CSS cut into tokens as a browser does it (CSS Syntax 3, section 4), and written again from what the tokens say.
/// Everything is decided on the decoded text, and nothing of the source is copied, so what is checked is what the
/// browser reads: <c>\75 rl(</c> is <c>url(</c> here too.
/// </summary>
internal static class CssTokenizer
{
    public static List<CssToken> Read(string css) => new Reader(css).ReadAll();

    /// <summary>
    /// Writes a token. No <c>&lt;</c> it writes can start a tag and no <c>&amp;</c> an entity, so the text means the same in
    /// a style element, in one inside an svg (which a browser reads as ordinary markup) and in an attribute.
    /// </summary>
    public static void Write(StringBuilder output, CssToken token)
    {
        // The nesting selector's & is kept apart from a name after it: together they could read as an entity
        if (output.Length > 0 && output[^1] == '&' &&
            token.Type is CssTokenType.Ident or CssTokenType.Function or CssTokenType.Hash)
        {
            output.Append("/**/");
        }

        switch (token.Type)
        {
            case CssTokenType.Whitespace when output.Length > 1 && output[^1] == ' ' && output[^2] == '<':
                break; // written with the <
            case CssTokenType.Whitespace:
                output.Append(' ');
                break;
            case CssTokenType.Comment:
                // kept, empty: without it "ur/**/l(" would become a name it wasn't
                output.Append("/**/");
                break;
            case CssTokenType.Ident:
                WriteIdent(output, token.Text);
                break;
            case CssTokenType.Function:
                WriteIdent(output, token.Text);
                output.Append('(');
                break;
            case CssTokenType.AtKeyword:
                output.Append('@');
                WriteIdent(output, token.Text);
                break;
            case CssTokenType.Hash:
                output.Append('#');
                WriteName(output, token.Text, isIdent: token.IsId);
                break;
            case CssTokenType.String:
                WriteString(output, token.Text);
                break;
            case CssTokenType.Url:
                output.Append("url(");
                WriteString(output, token.Text);
                output.Append(')');
                break;
            case CssTokenType.Number:
                output.Append(token.Text);
                WriteUnit(output, token.Unit);
                break;
            case CssTokenType.Punctuation:
                output.Append(token.Text);
                break;
            case CssTokenType.Delim:
                output.Append(token.Text);
                if (token.Text == "<")
                {
                    // "(width < 600px)": never followed by what would make it a tag. "<=" needs its two characters
                    // together, so the next token takes the space away again
                    output.Append(' ');
                }
                else if (token.Text == "=" && output.Length > 2 && output[^2] == ' ' && output[^3] == '<')
                {
                    output.Remove(output.Length - 2, 1);
                }

                break;
            default:
                throw new ArgumentException($"A {token.Type} token is never written");
        }
    }

    private static void WriteIdent(StringBuilder output, string name) => WriteName(output, name, isIdent: true);

    private static void WriteName(StringBuilder output, string name, bool isIdent)
    {
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            var startsAsNumber = isIdent && char.IsAsciiDigit(c) && (i == 0 || (i == 1 && name[0] == '-'));
            var isLoneDash = isIdent && c == '-' && name.Length == 1;
            if (IsNameChar(c) && !startsAsNumber && !isLoneDash)
            {
                output.Append(c);
            }
            else
            {
                WriteEscaped(output, c);
            }
        }
    }

    private static void WriteUnit(StringBuilder output, string unit)
    {
        if (unit == "%")
        {
            output.Append('%');
        }
        else if (unit.Length > 0 && unit[0] is 'e' or 'E' && (unit.Length == 1 || !char.IsAsciiLetter(unit[1])))
        {
            // the unit "e3" of 1\65 3 isn't an exponent
            WriteEscaped(output, unit[0]);
            WriteName(output, unit[1..], isIdent: false);
        }
        else if (unit.Length > 0)
        {
            WriteIdent(output, unit);
        }
    }

    private static void WriteString(StringBuilder output, string text)
    {
        output.Append('"');
        foreach (var c in text)
        {
            if (c is '"' or '\\' or '<' or '&' || c < ' ' || c == 0x7f)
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
                return new CssToken(CssTokenType.Whitespace, "");
            }

            if (c == '/' && Peek(1) == '*')
            {
                var end = _css.IndexOf("*/", _at + 2, StringComparison.Ordinal);
                _at = end < 0 ? _css.Length : end + 2;
                return new CssToken(CssTokenType.Comment, "");
            }

            // The marks that once hid a style element from old browsers say nothing
            if (Starts("<!--"))
            {
                _at += 4;
                return new CssToken(CssTokenType.Whitespace, "");
            }

            if (Starts("-->"))
            {
                _at += 3;
                return new CssToken(CssTokenType.Whitespace, "");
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
                case '#' when IsNameChar(Peek()) || StartsEscape(0):
                    var isId = StartsIdent(0);
                    return new CssToken(CssTokenType.Hash, ReadName(), IsId: isId);
                case '@' when StartsIdent(0):
                    return new CssToken(CssTokenType.AtKeyword, ReadName());
                case ':' or ';' or ',' or '(' or ')' or '[' or ']' or '{' or '}':
                    return new CssToken(CssTokenType.Punctuation, c.ToString());
                case '\\':
                    return new CssToken(CssTokenType.Bad, "");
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

            var number = _css[start.._at];
            if (Peek() == '%')
            {
                _at++;
                return new CssToken(CssTokenType.Number, number, "%");
            }

            return new CssToken(CssTokenType.Number, number, StartsIdent(0) ? ReadName() : "");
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

            var argument = _at;
            while (argument < _css.Length && IsWhitespace(_css[argument]))
            {
                argument++;
            }

            if (argument < _css.Length && _css[argument] is '"' or '\'')
            {
                return new CssToken(CssTokenType.Function, name);
            }

            _at = argument;
            return ReadUrl();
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
