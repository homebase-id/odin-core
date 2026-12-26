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
        // A public key as a JWK, written the ways a key comes written
        //

        /// <summary>The x and y of a key's public half, each as its JWK holds it: base64url of 48 bytes.</summary>
        public static (string x, string y) Coordinates(EccFullKeyData key)
        {
            using var jwk = JsonDocument.Parse(Base64UrlEncoder.DecodeString(key.PublicKeyJwkBase64Url()));
            return (jwk.RootElement.GetProperty("x").GetString(), jwk.RootElement.GetProperty("y").GetString());
        }

        /// <summary>The JWK with its four members only, as <see cref="EccPublicKeyData.PublicKeyJwk"/> writes it.</summary>
        public static string PlainJwk(string x, string y) =>
            "{\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"" + x + "\",\"y\":\"" + y + "\"}";

        /// <summary>
        /// The JWK as a browser's exportKey("jwk") writes it: "ext" and "key_ops" added, members in its own order.
        /// 200 bytes, so base64 of it with padding ends in one =.
        /// </summary>
        public static string BrowserJwk(string x, string y) =>
            "{\"crv\":\"P-384\",\"ext\":true,\"key_ops\":[\"verify\"],\"kty\":\"EC\",\"x\":\"" + x + "\",\"y\":\"" + y + "\"}";

        /// <summary>The d of a key's private half, as its private JWK holds it: base64url of 48 bytes.</summary>
        public static string PrivateScalar(SensitiveByteArray pwd, EccFullKeyData key)
        {
            using var jwk = JsonDocument.Parse(key.PrivateKeyJwk(pwd));
            return jwk.RootElement.GetProperty("d").GetString();
        }

        /// <summary>
        /// The JWK of the private key as a browser's exportKey("jwk", privateKey) writes it: the members of the
        /// public key and "d", the private key itself.
        /// </summary>
        public static string BrowserPrivateJwk(string x, string y, string d) =>
            "{\"crv\":\"P-384\",\"d\":\"" + d + "\",\"ext\":true,\"key_ops\":[\"sign\"],\"kty\":\"EC\",\"x\":\"" + x + "\",\"y\":\"" + y + "\"}";

        /// <summary>
        /// The JWK with a "kid" added. A JWK without one is ASCII text in which no base64 group comes out as the
        /// 62nd or 63rd character, so its base64url and its standard base64 are the same text. The ? and the >
        /// of this kid stand where they make one group each come out so: the base64url of this JWK holds a _
        /// and a -, and its standard base64 a / and a +. 183 bytes, so there is no padding either way.
        /// </summary>
        public static string JwkWithAKid(string x, string y) =>
            "{\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"" + x + "\",\"y\":\"" + y + "\",\"kid\":\"a?bc>d\"}";

        /// <summary>Base64url text in the standard alphabet: + for - and / for _.</summary>
        public static string InTheStandardAlphabet(string base64Url) => base64Url.Replace('-', '+').Replace('_', '/');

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
