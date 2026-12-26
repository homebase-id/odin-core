using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Identity;
using static Odin.Signatures.Tests.TestHelpers;

namespace Odin.Signatures.Tests
{
    /// <summary>
    /// Writes the signed envelope vectors of src/apps/Odin.Signatures/vectors: walkthrough.json, valid/ and
    /// invalid/, and keys.json when it is not there. canonical-json.json is written by hand and is left alone.
    /// Run it on purpose only, and by the name of one of its two tests: signatures are random, so
    /// WriteTheVectors changes every file. WriteOnlyTheMissingVectors writes the files that are not there and
    /// leaves the others as they are: that is how a vector is added.
    ///
    ///   dotnet test tests/apps/Odin.Signatures.Tests --filter "FullyQualifiedName~VectorGenerator.WriteOnlyTheMissingVectors"
    ///   dotnet test tests/apps/Odin.Signatures.Tests --filter "FullyQualifiedName~VectorGenerator.WriteTheVectors"
    ///
    /// then build again (the build copies the files beside the tests) and run the tests.
    /// </summary>
    public class VectorGenerator
    {
        // All in the past: the generator closes with the library, which looks at the clock before it closes
        private const string EnvelopeTime = "2026-12-26T14:16:54Z";
        private const string OdinSignsAt = "2026-12-26T14:17:02Z";
        private const string ThorSignsAt = "2026-12-26T14:18:40Z";
        private const string ClosedAt = "2026-12-26T14:20:00Z";
        private const string FiveMinutesAfterClosing = "2026-12-26T14:25:00Z";
        private const string FiveMinutesAndASecondAfterClosing = "2026-12-26T14:25:01Z";
        private const string ClosedAgainAt = "2027-12-28T13:20:00Z";

        private const string Odin = "odin.valhalla.com";
        private const string Thor = "thor.valhalla.com";
        private const string Loki = "loki.valhalla.com";
        private const string Notarius = "notarius.odin.earth";
        private const string SecondNotarius = "notarius.asgard.earth";

        private static readonly byte[] Contract = Encoding.UTF8.GetBytes("We agree to the sale of the boat.\n");
        private static readonly byte[] Photo = Enumerable.Range(0, 1000).Select(i => (byte)(i * 7)).ToArray();

        private static readonly JsonSerializerOptions Readable = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private Dictionary<string, (SensitiveByteArray pwd, EccFullKeyData key)> _keys;
        private string _folder;
        private bool _onlyTheMissing;

        [Test]
        [Explicit("Writes the vector files anew; every run changes them")]
        public Task WriteTheVectors() => WriteVectors(onlyTheMissing: false);

        [Test]
        [Explicit("Writes the vector files that are not there; the others are left as they are")]
        public Task WriteOnlyTheMissingVectors() => WriteVectors(onlyTheMissing: true);

        private async Task WriteVectors(bool onlyTheMissing)
        {
            _onlyTheMissing = onlyTheMissing;
            _folder = Vectors.SourceFolder;
            Directory.CreateDirectory(Path.Combine(_folder, "valid"));
            Directory.CreateDirectory(Path.Combine(_folder, "invalid"));
            _keys = ReadOrWriteKeys();

            //
            // Valid
            //

            var oneSigner = NewEnvelope(signers: null);
            Sign(oneSigner, Odin, OdinSignsAt, "seller");
            Write("valid", "one-signer", "One signature, no Signers list, not closed.",
                intact: true, complete: false, keysConfirmed: true, Tree(oneSigner));

            var closed = NewEnvelope(new[] { Odin, Thor });
            Sign(closed, Odin, OdinSignsAt, "seller");
            Sign(closed, Thor, ThorSignsAt, "buyer");
            var beforeClosing = Tree(closed);
            await Close(closed, Notarius, ClosedAt);
            Write("valid", "two-signers-closed", "Both identities on the Signers list have signed, and a notarius has closed the envelope.",
                intact: true, complete: true, keysConfirmed: true, Tree(closed));
            WriteWalkthrough(closed, beforeClosing);

            var oneOfTwo = NewEnvelope(new[] { Odin, Thor });
            Sign(oneOfTwo, Thor, ThorSignsAt, "buyer");
            Write("valid", "one-of-two-signed", "One of the two identities on the Signers list has signed: intact, not complete.",
                intact: true, complete: false, keysConfirmed: true, Tree(oneOfTwo));

            var closedTwice = SignedEnvelope.Deserialize(closed.GetCompactSortedJson());
            await Close(closedTwice, SecondNotarius, ClosedAgainAt);
            Write("valid", "closed-twice", "Closed, and closed again later by another notarius. The second closure covers the envelope, the signatures and the first closure.",
                intact: true, complete: true, keysConfirmed: true, Tree(closedTwice));

            WriteRaw("valid", "written-another-way",
                "The envelope of two-signers-closed.json written another way: members in the opposite order, every text as \\u escapes, whitespace between all tokens. It is the same envelope.",
                intact: true, complete: true, keysConfirmed: true, WrittenAnotherWay(JsonNode.Parse(closed.GetCompactSortedJson())));

            var forged = NewEnvelope(new[] { Odin, Thor });
            Sign(forged, Odin, OdinSignsAt, "seller");
            Sign(forged, Thor, ThorSignsAt, "buyer", keyOf: Loki);
            Write("valid", "key-not-confirmed",
                "The signature that names thor.valhalla.com was made with the key of loki.valhalla.com and carries that key. It verifies with the key it carries, so the envelope is intact; the key is not thor's (keys.json), so the keys are not confirmed.",
                intact: true, complete: true, keysConfirmed: false, Tree(forged));

            var plain = new EnvelopeData { EnvelopeType = EnvelopeData.EnvelopeTypeDocument, TimeStamp = At(EnvelopeTime) };
            plain.Contents.Add(NewContent("contract.txt", Contract, 1));
            plain.Contents.Add(NewContent("boat.jpg", Photo, 2));
            var twoContents = new SignedEnvelope { Envelope = plain };
            Sign(twoContents, Odin, OdinSignsAt, role: null);
            Write("valid", "two-contents", "Two contents; no EnvelopeSubType, Signers, AdditionalInfo or Role: a member that has no value is left out.",
                intact: true, complete: false, keysConfirmed: true, Tree(twoContents));

            var withinTheTolerance = NewEnvelope(new[] { Odin, Thor });
            Sign(withinTheTolerance, Odin, OdinSignsAt, "seller");
            Sign(withinTheTolerance, Thor, FiveMinutesAfterClosing, "buyer");
            await Close(withinTheTolerance, Notarius, ClosedAt);
            Write("valid", "signed-within-the-tolerance",
                "thor's signature is dated exactly five minutes after the first closure, the clock tolerance: his clock ran ahead of the notarius' clock. It is accepted; one second later it is not (invalid/signature-after-closure.json).",
                intact: true, complete: true, keysConfirmed: true, Tree(withinTheTolerance));

            //
            // Invalid: each is a good envelope but for the one thing its description names
            //

            var t = Tree(closed);
            Content(t)["ContentHash"] = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("another contract")));
            Write("invalid", "changed-content-hash", "The ContentHash was changed after signing.", t);

            t = Tree(closed);
            ((List<object>)Envelope(t)["Signers"]).Add(Loki);
            Write("invalid", "changed-signers-list", "loki.valhalla.com was added to the Signers list after signing.", t);

            t = Tree(closed);
            Envelope(t)["Signers"] = new List<object> { Odin };
            Write("invalid", "changed-signers-list-shorter", "thor.valhalla.com was taken off the Signers list after signing.", t);

            t = Tree(NewEnvelope(new[] { Odin, Thor }));
            var covered = CanonicalJson.Serialize(Envelope(t));
            SignaturesOf(t).Add(ByHand(Odin, covered, OdinSignsAt, "seller"));
            SignaturesOf(t).Add(ByHand(Loki, covered, ThorSignsAt, "buyer"));
            Write("invalid", "signer-outside-the-list", "loki.valhalla.com has signed (a good signature of this envelope) and is not on the Signers list.", t);

            t = Tree(NewEnvelope(new[] { Odin, Thor }));
            covered = CanonicalJson.Serialize(Envelope(t));
            SignaturesOf(t).Add(ByHand(Odin, covered, OdinSignsAt, "seller"));
            SignaturesOf(t).Add(ByHand(Thor, covered, FiveMinutesAndASecondAfterClosing, "buyer"));
            ClosuresOf(t).Add(ByHand(Notarius, CanonicalJson.Serialize(t), ClosedAt));
            Write("invalid", "signature-after-closure", "Every signature verifies and the closure covers both, but thor's signature is dated five minutes and one second after the first closure: one second more than the clock tolerance.", t);

            t = Tree(await OneSignerClosed());
            SignaturesOf(t).Add(ByHand(Thor, CanonicalJson.Serialize(Envelope(t)), ThorSignsAt, "buyer"));
            Write("invalid", "signature-added-after-closure", "thor's signature (a good one, dated before the closure) was added after the envelope was closed: the closure does not cover it.", t);

            t = Tree(NewEnvelope(new[] { Odin }));
            Envelope(t)["Version"] = 3;
            SignaturesOf(t).Add(ByHand(Odin, CanonicalJson.Serialize(Envelope(t)), OdinSignsAt, "seller"));
            Write("invalid", "unknown-version", "The envelope has Version 3. It is signed as such, so the version is all that is wrong with it.", t);

            t = Tree(NewEnvelope(new[] { Odin }));
            SignaturesOf(t).Add(ByHand(Odin, CanonicalJson.Serialize(Envelope(t)), OdinSignsAt, "seller", version: 3));
            Write("invalid", "unknown-signature-version", "The signature has Version 3, and is signed as such.", t);

            t = Tree(NewEnvelope(new[] { Odin }));
            Envelope(t).Remove("Version");
            SignaturesOf(t).Add(ByHand(Odin, CanonicalJson.Serialize(Envelope(t)), OdinSignsAt, "seller"));
            Write("invalid", "no-version", "The envelope has no Version, which is required. It is signed as such.", t);

            t = Tree(NewEnvelope(new[] { Odin }));
            SignaturesOf(t).Add(ByHand(Odin, CanonicalJson.Serialize(Envelope(t)), OdinSignsAt, "seller", signatureAlgorithm: "ES512"));
            Write("invalid", "unknown-algorithm", "The SignatureAlgorithm is ES512, which this version does not know, and the signature is signed as such.", t);

            t = Tree(NewEnvelope(new[] { Odin }));
            SignaturesOf(t).Add(ByHand(Odin, CanonicalJson.Serialize(Envelope(t)), OdinSignsAt, "seller", dataHashAlgorithm: "SHA-512"));
            Write("invalid", "unknown-hash-algorithm", "The DataHashAlgorithm is SHA-512, and the signature is signed as such.", t);

            t = Tree(NewEnvelope(signers: null));
            covered = CanonicalJson.Serialize(Envelope(t));
            SignaturesOf(t).Add(ByHand(Odin, covered, OdinSignsAt, "seller"));
            SignaturesOf(t).Add(ByHand(Odin, covered, ThorSignsAt, "witness"));
            Write("invalid", "identity-signs-twice", "odin.valhalla.com has signed twice, as seller and as witness. Both are good signatures.", t);

            Write("invalid", "nobody-signed", "No signature.", Tree(NewEnvelope(new[] { Odin, Thor })));

            t = Tree(closed);
            Signature(t)["Role"] = "witness";
            Write("invalid", "changed-role", "The Role of odin's signature was changed from seller to witness after signing.", t);

            t = Tree(oneSigner);
            var signature = Signature(t);
            var withoutSignature = new SortedDictionary<string, object>(signature, StringComparer.Ordinal);
            withoutSignature.Remove("Signature");
            signature["Signature"] = Convert.ToBase64String(_keys[Odin].key.Sign(_keys[Odin].pwd, CanonicalJson.Serialize(withoutSignature)));
            Write("invalid", "signature-in-der", "The signature is a good one but written in DER form, not as the two numbers one after the other.", t);

            t = Tree(NewEnvelope(signers: null));
            var pwd = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
            var p256 = new EccFullKeyData(pwd, EccKeySize.P256, 1);
            var byP256 = ByHand(Odin, CanonicalJson.Serialize(Envelope(t)), OdinSignsAt, "seller", sign: false);
            byP256["PublicKeyJwkBase64Url"] = p256.PublicKeyJwkBase64Url();
            using (var ecdsa = ECDsa.Create(p256.OpenPrivateKey(pwd)))
            {
                byP256["Signature"] = Convert.ToBase64String(ecdsa.SignData(CanonicalJson.Serialize(byP256), HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            }

            SignaturesOf(t).Add(byP256);
            Write("invalid", "key-on-another-curve", "The key is on P-256 and the signature is ECDSA with SHA-256 (64 bytes), named ES384.", t);

            var json = PrettyText(Tree(oneSigner)).Replace("\"price\": \"1500.00 EUR\"", "\"price\": 1500.5");
            if (!json.Contains("1500.5"))
                throw new Exception("the price was not replaced");
            WriteRaw("invalid", "decimal-in-additional-info", "The AdditionalInfo holds a decimal, 1500.5. An amount goes in as text.",
                intact: false, complete: false, keysConfirmed: null, json);

            json = PrettyText(Tree(oneSigner)).Replace("\"Role\": \"seller\"", "\"Role\": null");
            if (!json.Contains("null"))
                throw new Exception("the role was not replaced");
            WriteRaw("invalid", "null-member", "The Role is written as null. A member that has no value is left out.",
                intact: false, complete: false, keysConfirmed: null, json);

            t = Tree(NewEnvelope(signers: null));
            Envelope(t)["Comment"] = "not a member of the format";
            SignaturesOf(t).Add(ByHand(Odin, CanonicalJson.Serialize(Envelope(t)), OdinSignsAt, "seller"));
            Write("invalid", "unknown-member", "The envelope has a member this version does not know. It is signed as such.", t);

            t = Tree(NewEnvelope(signers: null));
            Envelope(t)["TimeStamp"] = At(EnvelopeTime).milliseconds;
            SignaturesOf(t).Add(ByHand(Odin, CanonicalJson.Serialize(Envelope(t)), OdinSignsAt, "seller"));
            Write("invalid", "timestamp-is-a-number", "The envelope's TimeStamp is a number, the milliseconds since 1970, not text. It is signed as such.", t);

            t = Tree(NewEnvelope(signers: null));
            SignaturesOf(t).Add(ByHand(Odin, CanonicalJson.Serialize(Envelope(t)), "2026-12-26T14:17:02.000Z", "seller"));
            Write("invalid", "timestamp-with-a-fraction", "The TimeStamp of the signature is written with a fraction of a second, 2026-12-26T14:17:02.000Z: a real time in another spelling. It is signed as such.", t);

            t = Tree(NewEnvelope(signers: null));
            SignaturesOf(t).Add(ByHand(Odin, CanonicalJson.Serialize(Envelope(t)), "2026-12-26T14:17:02+00:00", "seller"));
            Write("invalid", "timestamp-with-an-offset", "The TimeStamp of the signature is written with an offset for UTC, 2026-12-26T14:17:02+00:00, where the one spelling has a Z. It is signed as such.", t);

            // An identity is held to the rules of its name. The signature is made with odin's key over the
            // signature as it is written, so the underscore in the name is all that is wrong
            t = Tree(NewEnvelope(signers: null));
            var byAnotherName = ByHand(Odin, CanonicalJson.Serialize(Envelope(t)), OdinSignsAt, "seller", sign: false);
            byAnotherName["Identity"] = "odin_allfather.valhalla.com";
            byAnotherName["Signature"] = Convert.ToBase64String(Es384.Sign(_keys[Odin].pwd, _keys[Odin].key, CanonicalJson.Serialize(byAnotherName)));
            SignaturesOf(t).Add(byAnotherName);
            Write("invalid", "identity-with-an-underscore",
                "The Identity of the signature is odin_allfather.valhalla.com: an underscore is not a character of an identity, which holds a to z, 0 to 9, - and . only. With a hyphen in its place the name is one an identity may have. The signature is made with odin's key (keys.json) and is signed as such.", t);

            // The key text is base64url without padding. In each of the two the signature is odin's, over the
            // signature as it is written, so the way the key text is written is all that is wrong
            var (x, y) = Coordinates(_keys[Odin].key);

            var withPadding = Base64UrlEncoder.Encode(BrowserJwk(x, y)) + "=";
            if (InTheStandardAlphabet(withPadding) != Convert.ToBase64String(Encoding.UTF8.GetBytes(BrowserJwk(x, y))))
                throw new Exception("the key text takes no padding, or holds a - or a _");
            t = Tree(NewEnvelope(signers: null));
            SignaturesOf(t).Add(ByHandWithKeyText(Odin, CanonicalJson.Serialize(Envelope(t)), OdinSignsAt, "seller", withPadding));
            Write("invalid", "key-with-padding",
                "The PublicKeyJwkBase64Url ends with =: it is written with padding, and a key text is base64url without. Without the = it is odin's key, as a browser exports it. The signature is odin's and is signed as such.", t);

            var inBase64Url = Base64UrlEncoder.Encode(JwkWithAKid(x, y));
            var inTheStandardAlphabet = InTheStandardAlphabet(inBase64Url);
            if (!inBase64Url.Contains('-') || !inBase64Url.Contains('_') ||
                inTheStandardAlphabet != Convert.ToBase64String(Encoding.UTF8.GetBytes(JwkWithAKid(x, y))))
                throw new Exception("the key text is the same in the two alphabets, or takes padding");
            t = Tree(NewEnvelope(signers: null));
            SignaturesOf(t).Add(ByHandWithKeyText(Odin, CanonicalJson.Serialize(Envelope(t)), OdinSignsAt, "seller", inTheStandardAlphabet));
            Write("invalid", "key-in-the-standard-alphabet",
                "The PublicKeyJwkBase64Url is written in the standard base64 alphabet: it holds a + and a / where base64url has a - and a _. With those it is odin's key; the JWK has a kid, whose text is what makes the two alphabets differ. The signature is odin's and is signed as such.", t);

            // The JWK of odin's private key, as a browser exports it: the members of the public key and d
            var privateJwk = BrowserPrivateJwk(x, y, PrivateScalar(_keys[Odin].pwd, _keys[Odin].key));
            t = Tree(NewEnvelope(signers: null));
            SignaturesOf(t).Add(ByHandWithKeyText(Odin, CanonicalJson.Serialize(Envelope(t)), OdinSignsAt, "seller", Base64UrlEncoder.Encode(privateJwk)));
            Write("invalid", "key-holds-the-private-key",
                "The JWK in PublicKeyJwkBase64Url has a d member: it is odin's private key (the test key of keys.json), as a browser's exportKey(\"jwk\", privateKey) writes it, where the public key belongs. Without the d it is odin's public key. The signature is odin's and is signed as such.", t);

            // An envelope carries at most 100 closures. Every one of the 101 is a good closure, made a day
            // after the one before, by the two notarii in turn
            t = Tree(oneSigner);
            for (var i = 0; i < 101; i++)
                ClosuresOf(t).Add(ByHand(i % 2 == 0 ? Notarius : SecondNotarius, CanonicalJson.Serialize(t), Iso(At(ClosedAt).AddDays(i))));
            Write("invalid", "too-many-closures",
                "The envelope of one-signer.json with 101 closures, one more than an envelope carries. Every closure is a good one and covers everything before it; without the last the envelope is intact.", t);
        }

        //
        // Making envelopes
        //

        private SignedEnvelope NewEnvelope(string[] signers)
        {
            var envelope = new EnvelopeData
            {
                EnvelopeType = EnvelopeData.EnvelopeTypeContract,
                EnvelopeSubType = "sale",
                TimeStamp = At(EnvelopeTime)
            };
            envelope.Contents.Add(NewContent("contract.txt", Contract, 1));
            if (signers != null)
                envelope.SetSigners(signers.Select(s => new OdinId(s)));
            envelope.SetAdditionalInfo(new SortedDictionary<string, object>
            {
                { "title", "Sale of a boat" },
                { "price", "1500.00 EUR" },
                { "pages", 1 },
                { "final", true },
                { "boat", new SortedDictionary<string, object> { { "name", "Skíðblaðnir" }, { "berths", 4 } } },
                { "witnesses", new List<object> { "Huginn", "Muninn" } }
            });
            return new SignedEnvelope { Envelope = envelope };
        }

        // A fixed nonce, so the content hash is the same in every run
        private static EnvelopeContent NewContent(string name, byte[] bytes, int number)
        {
            using var stream = new MemoryStream(bytes);
            return new EnvelopeContent(name, stream, SHA256.HashData(Encoding.UTF8.GetBytes($"signed envelope test vector nonce {number}")));
        }

        private void Sign(SignedEnvelope envelope, string identity, string at, string role, string keyOf = null)
        {
            var (pwd, key) = _keys[keyOf ?? identity];
            var prepared = envelope.PrepareEnvelopeSignature(new OdinId(identity), key.PublicKeyJwkBase64Url(), role);
            prepared.TimeStamp = At(at);
            envelope.AddEnvelopeSignature(prepared, Es384.Sign(pwd, key, prepared.GetBytesToSign()));
        }

        private async Task Close(SignedEnvelope envelope, string notarius, string at)
        {
            var (pwd, key) = _keys[notarius];
            var prepared = await envelope.PrepareNotariusPublicusAsync(new OdinId(notarius), key.PublicKeyJwkBase64Url(),
                (identity, jwk) => Task.FromResult(Es384.IsSameKey(_keys[identity.DomainName].key.PublicKeyJwkBase64Url(), jwk)));
            prepared.TimeStamp = At(at);
            envelope.AddNotariusPublicus(prepared, Es384.Sign(pwd, key, prepared.GetBytesToSign()));
        }

        private async Task<SignedEnvelope> OneSignerClosed()
        {
            var envelope = NewEnvelope(signers: null);
            Sign(envelope, Odin, OdinSignsAt, "seller");
            await Close(envelope, Notarius, ClosedAt);
            return envelope;
        }

        // With the identity's fixed key. The time goes in as it is to be written
        private SortedDictionary<string, object> ByHand(string identity, byte[] covered, object at, string role = null, int version = 1,
            string signatureAlgorithm = "ES384", string dataHashAlgorithm = "SHA-256", bool sign = true)
        {
            var (pwd, key) = _keys[identity];
            return SignedByHand(identity, pwd, key, covered, at, role, version, signatureAlgorithm, dataHashAlgorithm, sign);
        }

        // A good signature by the identity's fixed key, which it carries written as the text given
        private SortedDictionary<string, object> ByHandWithKeyText(string identity, byte[] covered, string at, string role, string keyText)
        {
            var (pwd, key) = _keys[identity];
            var signature = ByHand(identity, covered, at, role, sign: false);
            signature["PublicKeyJwkBase64Url"] = keyText;
            signature["Signature"] = Convert.ToBase64String(Es384.Sign(pwd, key, CanonicalJson.Serialize(signature)));
            return signature;
        }

        //
        // Writing files
        //

        private Dictionary<string, (SensitiveByteArray pwd, EccFullKeyData key)> ReadOrWriteKeys()
        {
            var file = Path.Combine(_folder, "keys.json");

            if (!File.Exists(file))
            {
                var pwd = Vectors.KeyPassword();
                var keys = new JsonArray();
                foreach (var identity in new[] { Odin, Thor, Loki, Notarius, SecondNotarius })
                {
                    var key = new EccFullKeyData(pwd, EccKeySize.P384, 1);
                    keys.Add(new JsonObject
                    {
                        ["identity"] = identity,
                        ["publicKeyJwkBase64Url"] = key.PublicKeyJwkBase64Url(),
                        ["privateKeyJwk"] = JsonNode.Parse(key.PrivateKeyJwk(pwd))
                    });
                }

                var document = new JsonObject
                {
                    ["description"] = "Test keys on P-384 for the signed envelope vectors, private halves included. Each is the signing key of the " +
                                      "identity it is listed with: the answer to 'keys confirmed' for the vectors. Never use them for anything else.",
                    ["keys"] = keys
                };
                File.WriteAllText(file, document.ToJsonString(Readable) + "\n");
            }

            return Vectors.Keys(file);
        }

        private void Write(string folder, string name, string description, SortedDictionary<string, object> signedEnvelope)
        {
            WriteRaw(folder, name, description, intact: false, complete: false, keysConfirmed: null, PrettyText(signedEnvelope));
        }

        private void Write(string folder, string name, string description, bool intact, bool complete, bool? keysConfirmed,
            SortedDictionary<string, object> signedEnvelope)
        {
            WriteRaw(folder, name, description, intact, complete, keysConfirmed, PrettyText(signedEnvelope));
        }

        // The signed envelope goes in as the text given, so its formatting is part of the vector
        private void WriteRaw(string folder, string name, string description, bool intact, bool complete, bool? keysConfirmed, string signedEnvelopeJson)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"description\": ").Append(JsonSerializer.Serialize(description, Readable)).Append(",\n");
            sb.Append("  \"intact\": ").Append(intact ? "true" : "false").Append(",\n");
            sb.Append("  \"complete\": ").Append(complete ? "true" : "false").Append(",\n");
            if (keysConfirmed != null)
                sb.Append("  \"keysConfirmed\": ").Append(keysConfirmed.Value ? "true" : "false").Append(",\n");
            sb.Append("  \"signedEnvelope\": ").Append(signedEnvelopeJson.Replace("\n", "\n  ")).Append('\n');
            sb.Append("}\n");

            var file = Path.Combine(_folder, folder, name + ".json");
            if (_onlyTheMissing && File.Exists(file))
                return;

            File.WriteAllText(file, sb.ToString());
            using var check = JsonDocument.Parse(File.ReadAllText(file)); // the file is JSON
        }

        private void WriteWalkthrough(SignedEnvelope closed, SortedDictionary<string, object> beforeClosing)
        {
            var file = Path.Combine(_folder, "walkthrough.json");
            if (_onlyTheMissing && File.Exists(file))
                return;

            var envelopeBytes = closed.Envelope.GetCanonicalJson();
            var content = closed.Envelope.Contents[0];
            var tree = Tree(closed);
            var closure = closed.NotariusPublicus[0];

            var document = new JsonObject
            {
                ["description"] = "The envelope of valid/two-signers-closed.json step by step, with the bytes and hashes of each step. " +
                                  "Texts are canonical JSON; their UTF-8 bytes are what is hashed and signed. Hashes are SHA-256, in base64.",
                ["content"] = new JsonObject
                {
                    ["name"] = content.Name,
                    ["bytesBase64"] = Convert.ToBase64String(Contract),
                    ["nonceBase64"] = Convert.ToBase64String(content.ContentNonce),
                    ["step"] = "ContentHash = SHA-256(nonce followed by bytes)",
                    ["contentHash"] = Convert.ToBase64String(content.ContentHash),
                    ["contentLength"] = content.ContentLength
                },
                ["envelope"] = new JsonObject
                {
                    ["envelope"] = Pretty(Envelope(tree)),
                    ["step"] = "DataHash of every signature = SHA-256(canonical JSON of Envelope)",
                    ["canonical"] = Encoding.UTF8.GetString(envelopeBytes),
                    ["canonicalUtf8Hex"] = Convert.ToHexString(envelopeBytes).ToLowerInvariant(),
                    ["dataHash"] = Convert.ToBase64String(SHA256.HashData(envelopeBytes))
                },
                ["signatures"] = new JsonArray(closed.Signatures.Select(s => (JsonNode)new JsonObject
                {
                    ["step"] = "Signature = ES384(canonical JSON of the signature without its Signature member), as r followed by s, 96 bytes",
                    ["bytesToSign"] = Encoding.UTF8.GetString(s.GetBytesToSign()),
                    ["signature"] = Convert.ToBase64String(s.Signature)
                }).ToArray()),
                ["closure"] = new JsonObject
                {
                    ["step"] = "DataHash of the first closure = SHA-256(canonical JSON of an object holding Envelope, Signatures and NotariusPublicus as an empty list)",
                    ["covers"] = CanonicalJson.SerializeToString(beforeClosing),
                    ["dataHash"] = Convert.ToBase64String(SHA256.HashData(CanonicalJson.Serialize(beforeClosing))),
                    ["bytesToSign"] = Encoding.UTF8.GetString(closure.GetBytesToSign()),
                    ["signature"] = Convert.ToBase64String(closure.Signature)
                },
                ["signedEnvelope"] = Pretty(tree)
            };

            File.WriteAllText(file, document.ToJsonString(Readable) + "\n");
        }

        private static string PrettyText(SortedDictionary<string, object> signedEnvelope) => Pretty(signedEnvelope).ToJsonString(Readable);

        // The members in the order the spec lists them, which is not the canonical order: any order reads the same
        private static readonly string[] MemberOrder =
        {
            "Envelope", "Signatures", "NotariusPublicus",
            "Version", "EnvelopeType", "EnvelopeSubType",
            "Name", "ContentHash", "ContentHashAlgorithm", "ContentLength", "ContentNonce",
            "DataHash", "DataHashAlgorithm", "Identity", "PublicKeyJwkBase64Url", "TimeStamp", "SignatureAlgorithm", "Role", "Signature",
            "Contents", "Signers", "AdditionalInfo"
        };

        private static JsonNode Pretty(object value)
        {
            switch (value)
            {
                case SortedDictionary<string, object> members:
                    var o = new JsonObject();
                    foreach (var name in members.Keys
                                 .OrderBy(k => Array.IndexOf(MemberOrder, k) < 0 ? int.MaxValue : Array.IndexOf(MemberOrder, k))
                                 .ThenBy(k => k, StringComparer.Ordinal))
                        o[name] = Pretty(members[name]);
                    return o;
                case List<object> list:
                    return new JsonArray(list.Select(Pretty).ToArray());
                case string text:
                    return JsonValue.Create(text);
                case bool flag:
                    return JsonValue.Create(flag);
                case int number:
                    return JsonValue.Create(number);
                default:
                    return JsonValue.Create((long)value);
            }
        }
    }
}
