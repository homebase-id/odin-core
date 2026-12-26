using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Odin.Signatures
{
    /// <summary>
    /// Canonical JSON by RFC 8785 for the values a signed envelope may hold: text, whole numbers,
    /// true/false, objects and lists. These are the bytes that get hashed and signed, the same on
    /// every platform. See SPEC.md.
    /// </summary>
    public static class CanonicalJson
    {
        /// <summary>
        /// The largest whole number, 2 to the 53rd less one; the smallest is its negative. Every number in that range
        /// is a double of its own, so none is read as another.
        /// </summary>
        public const long MaxNumber = (1L << 53) - 1;

        // How deep objects and lists may be nested, one inside the other. The levels are counted from the
        // document: the value that is written or read is level 1, and for a signed envelope that is the signed
        // envelope itself, so its Envelope is level 2 and AdditionalInfo level 3. A text, a number or
        // true/false is not a level of its own.
        private const int MaxDepth = 64;

        private const string AllowedValues = "the values allowed are text, whole numbers, true/false, objects and lists";

        private const string ObjectsAndListsInCode =
            "in code an object is an IDictionary<string, object>, and a list is an enumerable that is not a dictionary and not a byte[]";

        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        /// <summary>
        /// The canonical JSON of a value, as UTF-8 bytes. Text is a <see cref="string"/>, a whole number an
        /// <see cref="int"/> or a <see cref="long"/>, true/false a <see cref="bool"/>, an object an
        /// <see cref="IDictionary{TKey,TValue}"/> of string to object, a list an enumerable that is not a
        /// dictionary and not a byte[]. Anything else is refused: null, a dictionary of any other type, a byte[].
        /// </summary>
        /// <exception cref="SignedEnvelopeException">A value the format does not allow</exception>
        public static byte[] Serialize(object value)
        {
            return Utf8.GetBytes(SerializeToString(value));
        }

        public static string SerializeToString(object value)
        {
            var sb = new StringBuilder();
            Write(sb, value, "$", 1);
            return sb.ToString();
        }

        /// <summary>The problem with a value the format does not allow, or null when it is fine.</summary>
        public static string FindProblem(object value)
        {
            return FindProblem(value, levelsAbove: 0);
        }

        /// <summary>
        /// The same for a value that is a part of a document, <paramref name="levelsAbove"/> objects and lists
        /// around it, so that the levels of nesting are counted from the document and not from the part.
        /// </summary>
        internal static string FindProblem(object value, int levelsAbove)
        {
            try
            {
                Write(new StringBuilder(), value, "$", levelsAbove + 1);
                return null;
            }
            catch (SignedEnvelopeException e)
            {
                return e.Message;
            }
        }

        /// <summary>
        /// Reads a JSON text into objects (<see cref="SortedDictionary{TKey,TValue}"/>), lists
        /// (<see cref="List{T}"/>), text, whole numbers (<see cref="long"/>) and true/false. Any formatting is
        /// read: whitespace, member order and escapes do not matter. Refused: null, a number that is not whole
        /// or is beyond the range, a member name used twice, text that is not valid Unicode.
        /// </summary>
        /// <exception cref="SignedEnvelopeException">Not JSON, or a value the format does not allow</exception>
        public static object Parse(string json)
        {
            if (json == null)
                throw new SignedEnvelopeException("No JSON");

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(json, new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = MaxDepth
                });
            }
            catch (JsonException e)
            {
                throw new SignedEnvelopeException($"Not JSON: {e.Message}");
            }
            catch (ArgumentException)
            {
                // System.Text.Json refuses to turn text that holds half a surrogate pair, written out, into UTF-8
                throw new SignedEnvelopeException("Not JSON: the text is not valid Unicode (half of a surrogate pair)");
            }

            using (document)
            {
                return Read(document.RootElement, "$");
            }
        }

        //
        // Writing
        //

        // "level" is the level an object or a list has at this place: 1 for the document. A reader counts the
        // same way (JsonDocumentOptions.MaxDepth), so what is written is read back
        private static void Write(StringBuilder sb, object value, string path, int level)
        {
            switch (value)
            {
                case null:
                    throw new SignedEnvelopeException($"{path} has no value; a member without a value is left out, {AllowedValues}");

                case string text:
                    WriteText(sb, text, path);
                    break;

                case bool flag:
                    sb.Append(flag ? "true" : "false");
                    break;

                case int number:
                    WriteNumber(sb, number, path);
                    break;

                case long number:
                    WriteNumber(sb, number, path);
                    break;

                case IDictionary<string, object> members:
                    ThrowIfTooDeep(level, path);
                    sb.Append('{');
                    var firstMember = true;
                    // RFC 8785 section 3.2.3: by the UTF-16 code units of the names, whatever order the dictionary keeps
                    foreach (var name in members.Keys.OrderBy(k => k, StringComparer.Ordinal))
                    {
                        if (!firstMember)
                            sb.Append(',');
                        firstMember = false;
                        WriteText(sb, name, path);
                        sb.Append(':');
                        Write(sb, members[name], $"{path}.{name}", level + 1);
                    }

                    sb.Append('}');
                    break;

                // Before the lists: each of these is an enumerable too, and with nothing in it would be written
                // as an empty list, [], where an empty object or text was meant
                case not null when IsAnotherDictionaryOrBytes(value):
                    throw new SignedEnvelopeException(
                        $"{path} is a {value.GetType().Name}, which is neither an object nor a list: {ObjectsAndListsInCode}");

                case IEnumerable list:
                    ThrowIfTooDeep(level, path);
                    sb.Append('[');
                    var index = 0;
                    foreach (var item in list)
                    {
                        if (index > 0)
                            sb.Append(',');
                        Write(sb, item, $"{path}[{index}]", level + 1);
                        index++;
                    }

                    sb.Append(']');
                    break;

                default:
                    throw new SignedEnvelopeException($"{path} is a {value.GetType().Name}; {AllowedValues}");
            }
        }

        // A dictionary that is not one of string to object (a Dictionary<string, string>, a JsonObject), or bytes
        private static bool IsAnotherDictionaryOrBytes(object value)
        {
            return value is byte[] || value is IDictionary || value.GetType().GetInterfaces().Any(i =>
                i.IsGenericType && (i.GetGenericTypeDefinition() == typeof(IDictionary<,>) ||
                                    i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)));
        }

        private static void ThrowIfTooDeep(int level, string path)
        {
            if (level > MaxDepth)
                throw new SignedEnvelopeException($"{path} is nested deeper than {MaxDepth} levels");
        }

        private static void WriteNumber(StringBuilder sb, long number, string path)
        {
            if (number > MaxNumber || number < -MaxNumber)
                throw new SignedEnvelopeException($"{path} is a number beyond plus or minus {MaxNumber}");

            sb.Append(number.ToString(CultureInfo.InvariantCulture));
        }

        // RFC 8785 section 3.2.2.2
        private static void WriteText(StringBuilder sb, string text, string path)
        {
            sb.Append('"');
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                switch (c)
                {
                    case '"':
                        sb.Append("\\\"");
                        break;
                    case '\\':
                        sb.Append("\\\\");
                        break;
                    case '\b':
                        sb.Append("\\b");
                        break;
                    case '\t':
                        sb.Append("\\t");
                        break;
                    case '\n':
                        sb.Append("\\n");
                        break;
                    case '\f':
                        sb.Append("\\f");
                        break;
                    case '\r':
                        sb.Append("\\r");
                        break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                        {
                            sb.Append(c).Append(text[++i]);
                        }
                        else if (char.IsSurrogate(c))
                        {
                            throw new SignedEnvelopeException($"{path} holds text that is not valid Unicode (half of a surrogate pair)");
                        }
                        else
                        {
                            sb.Append(c);
                        }

                        break;
                }
            }

            sb.Append('"');
        }

        //
        // Reading
        //

        private static object Read(JsonElement element, string path)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    var members = new SortedDictionary<string, object>(StringComparer.Ordinal);
                    foreach (var member in element.EnumerateObject())
                    {
                        var name = ReadText(() => member.Name, path);
                        if (members.ContainsKey(name))
                            throw new SignedEnvelopeException($"{path} has the member {name} twice");
                        members[name] = Read(member.Value, $"{path}.{name}");
                    }

                    return members;

                case JsonValueKind.Array:
                    var list = new List<object>();
                    foreach (var item in element.EnumerateArray())
                        list.Add(Read(item, $"{path}[{list.Count}]"));
                    return list;

                case JsonValueKind.String:
                    return ReadText(element.GetString, path);

                case JsonValueKind.Number:
                    return ReadNumber(element.GetRawText(), path);

                case JsonValueKind.True:
                    return true;

                case JsonValueKind.False:
                    return false;

                default:
                    throw new SignedEnvelopeException($"{path} is null; a member without a value is left out, {AllowedValues}");
            }
        }

        private static string ReadText(Func<string> read, string path)
        {
            string text;
            try
            {
                text = read();
            }
            catch (InvalidOperationException)
            {
                // System.Text.Json refuses to turn an escaped half surrogate pair into a string
                throw new SignedEnvelopeException($"{path} holds text that is not valid Unicode");
            }

            WriteText(new StringBuilder(), text, path); // the same check a writer makes
            return text;
        }

        // A number is read the way a browser reads it, as an IEEE 754 double, so that 2, 2.0 and 20e-1 are the
        // same number on every platform. It has to come out whole and within the range.
        private static long ReadNumber(string raw, string path)
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                double.IsNaN(number) || double.IsInfinity(number) ||
                number != Math.Truncate(number) || number > MaxNumber || number < -MaxNumber)
            {
                throw new SignedEnvelopeException($"{path} is {raw}: a number has to be whole and within plus or minus {MaxNumber}");
            }

            return (long)number;
        }
    }
}
