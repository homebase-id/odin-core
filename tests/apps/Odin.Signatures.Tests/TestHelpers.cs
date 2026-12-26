using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Identity;
using Odin.Core.Time;

namespace Odin.Signatures.Tests
{
    /// <summary>
    /// What the tests and the vector generator share: keys, the parties of a test, a signed envelope as the
    /// tree of its JSON, and what another implementation would do by hand.
    /// </summary>
    public static class TestHelpers
    {
        public static (SensitiveByteArray pwd, EccFullKeyData key) NewKey(EccKeySize size = EccKeySize.P384)
        {
            var pwd = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
            return (pwd, new EccFullKeyData(pwd, size, 1));
        }

        //
        // The parties of a test: who signs and who closes, each with a signing key of its own
        //

        public class Party
        {
            public readonly OdinId Identity;
            public readonly SensitiveByteArray Pwd;
            public readonly EccFullKeyData Key;

            public Party(string identity)
            {
                Identity = new OdinId(identity);
                (Pwd, Key) = NewKey();
            }

            public string Jwk => Key.PublicKeyJwkBase64Url();
        }

        /// <summary>Each party's signing key, as the caller of the library knows it.</summary>
        public static SigningKeyCheck KeysOf(params Party[] parties)
        {
            return (identity, publicKeyJwkBase64Url) => Task.FromResult(
                parties.Any(p => p.Identity == identity && Es384.IsSameKey(p.Jwk, publicKeyJwkBase64Url)));
        }

        public static void Sign(SignedEnvelope envelope, Party party, string role = null)
        {
            envelope.CreateEnvelopeSignature(party.Identity, party.Pwd, party.Key, role);
        }

        public static Task Close(SignedEnvelope envelope, Party notarius, SigningKeyCheck keys)
        {
            return envelope.SignNotariusPublicusAsync(notarius.Identity, notarius.Pwd, notarius.Key, keys);
        }

        //
        // A time as the format writes it, spelled out here as another implementation would do it
        //

        /// <summary>What a time in the one spelling looks like, as a regular expression.</summary>
        public const string TheOneSpelling = "^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$";

        private const string IsoFormat = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'";

        /// <summary>The one spelling of a time: 2026-12-26T14:16:54Z.</summary>
        public static string Iso(DateTimeOffset time) => time.ToUniversalTime().ToString(IsoFormat, CultureInfo.InvariantCulture);

        public static string Iso(UnixTimeUtc time) => Iso(time.ToDateTimeOffset());

        /// <summary>The time a text in the one spelling says.</summary>
        public static UnixTimeUtc At(string iso) => new UnixTimeUtc(DateTimeOffset.ParseExact(iso, IsoFormat,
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

        /// <summary>The same with a party's key.</summary>
        public static SortedDictionary<string, object> SignedByHand(Party party, byte[] covered, object timeStamp, string role = null)
        {
            return SignedByHand(party.Identity.DomainName, party.Pwd, party.Key, covered, timeStamp, role);
        }

        //
        // A signed envelope as the tree of its JSON, and the parts of the tree
        //

        public static SortedDictionary<string, object> Tree(SignedEnvelope envelope) =>
            (SortedDictionary<string, object>)CanonicalJson.Parse(envelope.GetCompactSortedJson());

        /// <summary>The signed envelope a reader makes of the tree.</summary>
        public static SignedEnvelope FromTree(SortedDictionary<string, object> tree) => SignedEnvelope.Deserialize(CanonicalJson.SerializeToString(tree));

        public static SortedDictionary<string, object> Envelope(SortedDictionary<string, object> t) => (SortedDictionary<string, object>)t["Envelope"];
        public static SortedDictionary<string, object> Content(SortedDictionary<string, object> t) => (SortedDictionary<string, object>)((List<object>)Envelope(t)["Contents"])[0];

        // "Of": the name Signatures alone is the library's namespace
        public static List<object> SignaturesOf(SortedDictionary<string, object> t) => (List<object>)t["Signatures"];
        public static List<object> ClosuresOf(SortedDictionary<string, object> t) => (List<object>)t["NotariusPublicus"];

        public static SortedDictionary<string, object> Signature(SortedDictionary<string, object> t) => (SortedDictionary<string, object>)SignaturesOf(t)[0];
        public static SortedDictionary<string, object> Closure(SortedDictionary<string, object> t) => (SortedDictionary<string, object>)ClosuresOf(t)[0];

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
