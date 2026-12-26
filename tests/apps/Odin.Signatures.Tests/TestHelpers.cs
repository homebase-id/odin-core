using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Time;

namespace Odin.Signatures.Tests
{
    /// <summary>
    /// What the tests and the vector generator share: keys, a signed envelope as the tree of its JSON, and
    /// what another implementation would do by hand.
    /// </summary>
    public static class TestHelpers
    {
        public static (SensitiveByteArray pwd, EccFullKeyData key) NewKey(EccKeySize size = EccKeySize.P384)
        {
            var pwd = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
            return (pwd, new EccFullKeyData(pwd, size, 1));
        }

        //
        // A time as the format writes it, spelled out here as another implementation would do it
        //

        /// <summary>The one spelling of a time: 2026-12-26T14:16:54Z.</summary>
        public static string Iso(DateTimeOffset time) => time.ToUniversalTime().ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'", CultureInfo.InvariantCulture);

        public static string Iso(UnixTimeUtc time) => Iso(time.ToDateTimeOffset());

        /// <summary>The time a text in the one spelling says.</summary>
        public static UnixTimeUtc At(string iso) => new UnixTimeUtc(DateTimeOffset.ParseExact(iso, "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal));

        /// <summary>
        /// A signature as another implementation would make it: the canonical JSON of the members, signed, no rule applied.
        /// The time goes in as it is to be written: text in the one spelling, or whatever a test wants refused.
        /// </summary>
        public static SortedDictionary<string, object> SignedByHand(string identity, SensitiveByteArray pwd, EccFullKeyData key,
            byte[] covered, object timeStamp, string role = null, int version = 1,
            string signatureAlgorithm = "ES384", string dataHashAlgorithm = "SHA-256", bool sign = true)
        {
            var signature = new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                { "Version", version },
                { "DataHash", Convert.ToBase64String(SHA256.HashData(covered)) },
                { "DataHashAlgorithm", dataHashAlgorithm },
                { "Identity", identity },
                { "PublicKeyJwkBase64Url", key.PublicKeyJwkBase64Url() },
                { "TimeStamp", timeStamp },
                { "SignatureAlgorithm", signatureAlgorithm }
            };
            if (role != null)
                signature["Role"] = role;
            if (sign)
                signature["Signature"] = Convert.ToBase64String(Es384.Sign(pwd, key, CanonicalJson.Serialize(signature)));
            return signature;
        }

        //
        // A signed envelope as the tree of its JSON, and the parts of the tree
        //

        public static SortedDictionary<string, object> Tree(SignedEnvelope envelope) =>
            (SortedDictionary<string, object>)CanonicalJson.Parse(envelope.GetCompactSortedJson());

        public static SortedDictionary<string, object> Envelope(SortedDictionary<string, object> t) => (SortedDictionary<string, object>)t["Envelope"];
        public static SortedDictionary<string, object> Content(SortedDictionary<string, object> t) => (SortedDictionary<string, object>)((List<object>)Envelope(t)["Contents"])[0];
        public static SortedDictionary<string, object> Signature(SortedDictionary<string, object> t) => (SortedDictionary<string, object>)((List<object>)t["Signatures"])[0];
        public static SortedDictionary<string, object> Closure(SortedDictionary<string, object> t) => (SortedDictionary<string, object>)((List<object>)t["NotariusPublicus"])[0];

        //
        // The same JSON written another way
        //

        /// <summary>Members last to first, every text as \uXXXX escapes, whitespace between all tokens.</summary>
        public static string WrittenAnotherWay(JsonNode node)
        {
            switch (node)
            {
                case JsonObject o:
                    return "{\n" + string.Join(" ,\n", o.Reverse().Select(m => Escaped(m.Key) + " :\t" + WrittenAnotherWay(m.Value))) + "\n}";
                case JsonArray a:
                    return "[ " + string.Join(" , ", a.Select(WrittenAnotherWay)) + " ]";
                case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                    return Escaped(v.GetValue<string>());
                default:
                    return node.ToJsonString();
            }
        }

        public static string Escaped(string text)
        {
            return "\"" + string.Concat(text.Select(c => "\\" + "u" + ((int)c).ToString("x4"))) + "\"";
        }
    }
}
