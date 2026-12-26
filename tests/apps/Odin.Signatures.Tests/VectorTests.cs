using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Odin.Signatures.Tests
{
    /// <summary>
    /// The test vectors of src/apps/Odin.Signatures/vectors: the same files another implementation tests
    /// itself with. Run under the invariant culture and under one that writes decimals with a comma.
    /// </summary>
    [TestFixture("")]
    [TestFixture("da-DK")]
    public class VectorTests
    {
        private readonly string _culture;
        private CultureInfo _saved;

        public VectorTests(string culture)
        {
            _culture = culture;
        }

        [SetUp]
        public void SetCulture()
        {
            _saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = new CultureInfo(_culture);
            if (_culture == "da-DK")
                Assert.That(1.5.ToString(), Is.EqualTo("1,5"), "the test does not run under a comma culture");
        }

        [TearDown]
        public void RestoreCulture()
        {
            CultureInfo.CurrentCulture = _saved;
        }

        public static IEnumerable<string> Valid() => Vectors.Files("valid");
        public static IEnumerable<string> Invalid() => Vectors.Files("invalid");

        [Test]
        public void TheVectorsTheIssueAsksForAreThere()
        {
            Assert.That(Valid(), Is.SupersetOf(new[] { "signed-within-the-tolerance.json" }));
            Assert.That(Valid().Count(), Is.GreaterThanOrEqualTo(8));
            Assert.That(Invalid(), Is.SupersetOf(new[]
            {
                "changed-content-hash.json", "changed-signers-list.json", "signer-outside-the-list.json",
                "signature-after-closure.json", "unknown-version.json", "unknown-algorithm.json",
                "timestamp-is-a-number.json", "timestamp-with-a-fraction.json", "timestamp-with-an-offset.json"
            }));
            Assert.That(File.Exists(Path.Combine(Vectors.Folder, "walkthrough.json")), Is.True);
            Assert.That(File.Exists(Path.Combine(Vectors.Folder, "canonical-json.json")), Is.True);
        }

        [TestCaseSource(nameof(Valid))]
        public async Task ASignedEnvelopeThatMustVerifyDoes(string file)
        {
            using var vector = Vectors.Read("valid", file);
            var json = vector.RootElement.GetProperty("signedEnvelope").GetRawText(); // as it is written in the file

            var envelope = SignedEnvelope.Deserialize(json);
            var intact = envelope.CheckIntact();
            var keys = await envelope.CheckKeysConfirmedAsync(Vectors.KeyCheck());

            Assert.That(vector.RootElement.GetProperty("intact").GetBoolean(), Is.True, "a vector under valid/ is intact");
            Assert.That(intact.Problem, Is.Null);
            Assert.That(intact.Intact, Is.True);
            Assert.That(intact.Complete, Is.EqualTo(vector.RootElement.GetProperty("complete").GetBoolean()), "complete");
            Assert.That(keys.KeysConfirmed, Is.EqualTo(vector.RootElement.GetProperty("keysConfirmed").GetBoolean()), "keys confirmed");

            // Written again and read again it is the same
            var again = SignedEnvelope.Deserialize(envelope.GetCompactSortedJson());
            Assert.That(again.CheckIntact().Problem, Is.Null);
            Assert.That(again.GetCompactSortedJson(), Is.EqualTo(envelope.GetCompactSortedJson()));
        }

        [TestCaseSource(nameof(Invalid))]
        public void ASignedEnvelopeThatMustNotVerifyDoesNot(string file)
        {
            using var vector = Vectors.Read("invalid", file);
            var json = vector.RootElement.GetProperty("signedEnvelope").GetRawText();
            Assert.That(vector.RootElement.GetProperty("intact").GetBoolean(), Is.False, "a vector under invalid/ is not intact");

            // A reader may refuse it outright or read it and find it not intact; it must do one of the two
            string problem;
            try
            {
                var result = SignedEnvelope.Deserialize(json).CheckIntact();
                Assert.That(result.Intact, Is.False, vector.RootElement.GetProperty("description").GetString());
                Assert.That(result.Complete, Is.False);
                problem = result.Problem;
            }
            catch (SignedEnvelopeException e)
            {
                problem = e.Message;
            }

            Assert.That(problem, Is.Not.Null.And.Not.Empty);
            TestContext.Out.WriteLine($"{file}: {problem}");
        }

        // What each invalid vector is refused for: the one thing its description names, and nothing else
        [TestCase("changed-content-hash.json", "The signature of odin.valhalla.com does not cover this envelope")]
        [TestCase("changed-signers-list.json", "The signature of odin.valhalla.com does not cover this envelope")]
        [TestCase("changed-signers-list-shorter.json", "The signature of odin.valhalla.com does not cover this envelope")]
        [TestCase("signer-outside-the-list.json", "loki.valhalla.com has signed and is not on the Signers list")]
        [TestCase("signature-after-closure.json", "The signature of thor.valhalla.com is dated more than 5 minutes after the first closure")]
        [TestCase("signature-added-after-closure.json", "The closure of notarius.odin.earth does not cover this envelope and what was signed before it")]
        [TestCase("unknown-version.json", "Envelope has the version 3; the one known is 1")]
        [TestCase("unknown-signature-version.json", "Signatures[0] has the version 3; the one known is 1")]
        [TestCase("no-version.json", "Envelope has no Version")]
        [TestCase("unknown-algorithm.json", "has the SignatureAlgorithm ES512; the one known is ES384")]
        [TestCase("unknown-hash-algorithm.json", "has the DataHashAlgorithm SHA-512; the one known is SHA-256")]
        [TestCase("identity-signs-twice.json", "odin.valhalla.com has signed twice")]
        [TestCase("nobody-signed.json", "Nobody has signed the envelope")]
        [TestCase("changed-role.json", "The signature of odin.valhalla.com does not verify")]
        [TestCase("signature-in-der.json", "needs a raw Signature of 96 bytes")]
        [TestCase("key-on-another-curve.json", "needs a public key on P-384")]
        [TestCase("decimal-in-additional-info.json", "a number has to be whole")]
        [TestCase("null-member.json", "is null; a member without a value is left out")]
        [TestCase("unknown-member.json", "Envelope has the member Comment, which this version of the format does not know")]
        [TestCase("timestamp-is-a-number.json", "Envelope.TimeStamp has to be a time in UTC to the second, written as text")]
        [TestCase("timestamp-with-a-fraction.json", "Signatures[0].TimeStamp has to be a time in UTC to the second, written as text")]
        [TestCase("timestamp-with-an-offset.json", "Signatures[0].TimeStamp has to be a time in UTC to the second, written as text")]
        [TestCase("identity-with-an-underscore.json", "Signatures[0].Identity has to be an identity: a domain name in lower case")]
        [TestCase("key-with-padding.json", "Signatures[0]: The signature of odin.valhalla.com needs a public key on P-384 as a base64url JWK")]
        [TestCase("key-in-the-standard-alphabet.json", "Signatures[0]: The signature of odin.valhalla.com needs a public key on P-384 as a base64url JWK")]
        [TestCase("key-holds-the-private-key.json", "Signatures[0]: The signature of odin.valhalla.com needs a public key on P-384 as a base64url JWK")]
        [TestCase("too-many-closures.json", "NotariusPublicus holds 101 closures: an envelope carries at most 100 closures")]
        public void AnInvalidVectorIsRefusedForWhatItsDescriptionNames(string file, string expectedProblem)
        {
            using var vector = Vectors.Read("invalid", file);
            var json = vector.RootElement.GetProperty("signedEnvelope").GetRawText();

            string problem;
            try
            {
                problem = SignedEnvelope.Deserialize(json).CheckIntact().Problem;
            }
            catch (SignedEnvelopeException e)
            {
                problem = e.Message;
            }

            Assert.That(problem, Does.Contain(expectedProblem));
        }

        // A vector whose key text is written another way is refused for that alone: written the one way the
        // text is odin's key, and the signature is that key's over the signature as the file has it
        [TestCase("key-with-padding.json")]
        [TestCase("key-in-the-standard-alphabet.json")]
        public void AVectorWithItsKeyTextWrittenAnotherWayIsGoodButForThat(string file)
        {
            using var vector = Vectors.Read("invalid", file);
            var tree = (SortedDictionary<string, object>)CanonicalJson.Parse(vector.RootElement.GetProperty("signedEnvelope").GetRawText());
            var signature = TestHelpers.Signature(tree);
            var asWritten = (string)signature["PublicKeyJwkBase64Url"];
            var theOneWay = asWritten.TrimEnd('=').Replace('+', '-').Replace('/', '_');

            Assert.That(asWritten, Is.Not.EqualTo(theOneWay));
            Assert.That(Es384.IsPublicKey(asWritten), Is.False);
            Assert.That(Es384.IsSameKey(theOneWay, Vectors.Keys()["odin.valhalla.com"].key.PublicKeyJwkBase64Url()), Is.True);

            Assert.That(signature["DataHash"], Is.EqualTo(Convert.ToBase64String(SHA256.HashData(CanonicalJson.Serialize(TestHelpers.Envelope(tree))))));
            var rawSignature = Convert.FromBase64String((string)signature["Signature"]);
            signature.Remove("Signature");
            Assert.That(Es384.Verify(theOneWay, CanonicalJson.Serialize(signature), rawSignature), Is.True);
        }

        // The vector whose key text is the JWK of the private key is refused for its d alone: without the d the
        // JWK is odin's public key, and the signature is that key's over the signature as the file has it
        [Test]
        public void TheVectorWhoseKeyHoldsThePrivateKeyIsGoodButForThat()
        {
            using var vector = Vectors.Read("invalid", "key-holds-the-private-key.json");
            var tree = (SortedDictionary<string, object>)CanonicalJson.Parse(vector.RootElement.GetProperty("signedEnvelope").GetRawText());
            var signature = TestHelpers.Signature(tree);
            var asWritten = (string)signature["PublicKeyJwkBase64Url"];

            var jwk = (SortedDictionary<string, object>)CanonicalJson.Parse(Odin.Core.Base64UrlEncoder.DecodeString(asWritten));
            Assert.That(jwk.Keys, Is.EquivalentTo(new[] { "crv", "d", "ext", "key_ops", "kty", "x", "y" }));
            Assert.That(jwk.Remove("d"), Is.True);
            var withoutD = Odin.Core.Base64UrlEncoder.Encode(CanonicalJson.SerializeToString(jwk));

            Assert.That(Es384.IsPublicKey(asWritten), Is.False);
            Assert.That(Es384.IsSameKey(withoutD, Vectors.Keys()["odin.valhalla.com"].key.PublicKeyJwkBase64Url()), Is.True);

            Assert.That(signature["DataHash"], Is.EqualTo(Convert.ToBase64String(SHA256.HashData(CanonicalJson.Serialize(TestHelpers.Envelope(tree))))));
            var rawSignature = Convert.FromBase64String((string)signature["Signature"]);
            signature.Remove("Signature");
            Assert.That(Es384.Verify(withoutD, CanonicalJson.Serialize(signature), rawSignature), Is.True);
        }

        // The vector whose identity has an underscore is refused for that character alone: with a hyphen in
        // its place the name is one a reader takes, and the signature is odin's key's over the signature as
        // the file has it
        [Test]
        public void TheVectorWhoseIdentityHasAnUnderscoreIsGoodButForThat()
        {
            using var vector = Vectors.Read("invalid", "identity-with-an-underscore.json");
            var tree = (SortedDictionary<string, object>)CanonicalJson.Parse(vector.RootElement.GetProperty("signedEnvelope").GetRawText());
            var signature = TestHelpers.Signature(tree);
            var asWritten = (string)signature["Identity"];
            Assert.That(asWritten, Is.EqualTo("odin_allfather.valhalla.com"));

            Assert.That(signature["DataHash"], Is.EqualTo(Convert.ToBase64String(SHA256.HashData(CanonicalJson.Serialize(TestHelpers.Envelope(tree))))));
            var rawSignature = Convert.FromBase64String((string)signature["Signature"]);
            var withoutSignature = new SortedDictionary<string, object>(signature, StringComparer.Ordinal);
            withoutSignature.Remove("Signature");
            Assert.That(Es384.IsSameKey((string)signature["PublicKeyJwkBase64Url"], Vectors.Keys()["odin.valhalla.com"].key.PublicKeyJwkBase64Url()), Is.True);
            Assert.That(Es384.Verify((string)signature["PublicKeyJwkBase64Url"], CanonicalJson.Serialize(withoutSignature), rawSignature), Is.True);

            // With the one character changed the document is read: every other member is as the format has it.
            // The signature was made over the name with the underscore, so it no longer verifies
            signature["Identity"] = asWritten.Replace('_', '-');
            var read = TestHelpers.FromTree(tree);
            Assert.That(read.Signatures[0].Identity.DomainName, Is.EqualTo("odin-allfather.valhalla.com"));
            Assert.That(read.CheckIntact().Problem, Is.EqualTo("The signature of odin-allfather.valhalla.com does not verify"));
        }

        // The vector with 101 closures is refused for their number alone: without the last it is intact, with
        // the hundred closures an envelope carries
        [Test]
        public async Task TheVectorWithTooManyClosuresIsGoodButForThat()
        {
            using var vector = Vectors.Read("invalid", "too-many-closures.json");
            var tree = (SortedDictionary<string, object>)CanonicalJson.Parse(vector.RootElement.GetProperty("signedEnvelope").GetRawText());
            var closures = TestHelpers.ClosuresOf(tree);
            Assert.That(closures.Count, Is.EqualTo(101));

            closures.RemoveAt(100);
            var hundred = TestHelpers.FromTree(tree);
            Assert.That(hundred.CheckIntact().Problem, Is.Null);
            Assert.That(hundred.NotariusPublicus.Count, Is.EqualTo(100));
            Assert.That((await hundred.CheckKeysConfirmedAsync(Vectors.KeyCheck())).KeysConfirmed, Is.True);
        }

        [Test]
        public void EveryInvalidVectorHasItsReasonChecked()
        {
            var withReason = GetType().GetMethod(nameof(AnInvalidVectorIsRefusedForWhatItsDescriptionNames))!
                .GetCustomAttributes(typeof(TestCaseAttribute), false).Cast<TestCaseAttribute>().Select(a => (string)a.Arguments[0]);
            Assert.That(Invalid(), Is.EquivalentTo(withReason));
        }

        [Test]
        public void TheWalkthroughGivesTheCanonicalBytesAndHashesOfAFixedEnvelope()
        {
            using var walkthrough = Vectors.Read("walkthrough.json");
            var root = walkthrough.RootElement;
            var signed = SignedEnvelope.Deserialize(root.GetProperty("signedEnvelope").GetRawText());
            Assert.That(signed.CheckIntact().Problem, Is.Null);

            // The content: SHA-256 over the nonce followed by the bytes
            var content = root.GetProperty("content");
            var bytes = content.GetProperty("bytesBase64").GetBytesFromBase64();
            var nonce = content.GetProperty("nonceBase64").GetBytesFromBase64();
            Assert.That(Convert.ToBase64String(SHA256.HashData(nonce.Concat(bytes).ToArray())), Is.EqualTo(content.GetProperty("contentHash").GetString()));
            Assert.That(signed.Envelope.Contents[0].ContentHash, Is.EqualTo(content.GetProperty("contentHash").GetBytesFromBase64()));
            Assert.That(signed.Envelope.Contents[0].ContentLength, Is.EqualTo(content.GetProperty("contentLength").GetInt64()));
            Assert.That(signed.Envelope.Contents[0].Name, Is.EqualTo(content.GetProperty("name").GetString()));
            Assert.That(signed.Envelope.Contents[0].Matches(bytes), Is.True);

            // The envelope: its canonical JSON and the hash every signature carries
            var envelope = root.GetProperty("envelope");
            var canonical = signed.Envelope.GetCanonicalJson();
            Assert.That(Encoding.UTF8.GetString(canonical), Is.EqualTo(envelope.GetProperty("canonical").GetString()));
            Assert.That(Convert.ToHexString(canonical).ToLowerInvariant(), Is.EqualTo(envelope.GetProperty("canonicalUtf8Hex").GetString()));
            Assert.That(Convert.ToBase64String(SHA256.HashData(canonical)), Is.EqualTo(envelope.GetProperty("dataHash").GetString()));
            Assert.That(CanonicalJson.SerializeToString(CanonicalJson.Parse(envelope.GetProperty("envelope").GetRawText())),
                Is.EqualTo(envelope.GetProperty("canonical").GetString()), "the envelope as the file shows it gives the same canonical JSON");
            Assert.That(signed.Signatures.Select(s => Convert.ToBase64String(s.DataHash)), Is.All.EqualTo(envelope.GetProperty("dataHash").GetString()));

            // The signatures: the bytes signed, and the signature over them
            var signatures = root.GetProperty("signatures").EnumerateArray().ToList();
            Assert.That(signatures.Count, Is.EqualTo(2));
            for (var i = 0; i < signatures.Count; i++)
            {
                Assert.That(Encoding.UTF8.GetString(signed.Signatures[i].GetBytesToSign()), Is.EqualTo(signatures[i].GetProperty("bytesToSign").GetString()));
                Assert.That(Es384.Verify(signed.Signatures[i].PublicKeyJwkBase64Url,
                    Encoding.UTF8.GetBytes(signatures[i].GetProperty("bytesToSign").GetString()),
                    signatures[i].GetProperty("signature").GetBytesFromBase64()), Is.True);
            }

            // The closure: what it covers, the hash of that, the bytes signed and the signature
            var closure = root.GetProperty("closure");
            Assert.That(Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(closure.GetProperty("covers").GetString()))),
                Is.EqualTo(closure.GetProperty("dataHash").GetString()));
            Assert.That(Convert.ToBase64String(signed.NotariusPublicus[0].DataHash), Is.EqualTo(closure.GetProperty("dataHash").GetString()));
            Assert.That(Encoding.UTF8.GetString(signed.NotariusPublicus[0].GetBytesToSign()), Is.EqualTo(closure.GetProperty("bytesToSign").GetString()));
            Assert.That(Es384.Verify(signed.NotariusPublicus[0].PublicKeyJwkBase64Url,
                Encoding.UTF8.GetBytes(closure.GetProperty("bytesToSign").GetString()),
                closure.GetProperty("signature").GetBytesFromBase64()), Is.True);

            // "covers" is the signed envelope with NotariusPublicus as an empty list
            var tree = (SortedDictionary<string, object>)CanonicalJson.Parse(root.GetProperty("signedEnvelope").GetRawText());
            tree["NotariusPublicus"] = new List<object>();
            Assert.That(CanonicalJson.SerializeToString(tree), Is.EqualTo(closure.GetProperty("covers").GetString()));
        }

        [Test]
        public async Task TheFixedKeysSignAndTheirSignaturesVerify()
        {
            var keys = Vectors.Keys();
            Assert.That(keys.Keys, Is.SupersetOf(new[] { "odin.valhalla.com", "thor.valhalla.com", "loki.valhalla.com", "notarius.odin.earth" }));

            using var walkthrough = Vectors.Read("walkthrough.json");
            var signed = SignedEnvelope.Deserialize(walkthrough.RootElement.GetProperty("signedEnvelope").GetRawText());

            // The public key listed with each private key is its public half, and is the key the vectors' signatures carry
            Assert.That(await Vectors.KeyCheck()(signed.Signatures[0].Identity, keys["odin.valhalla.com"].key.PublicKeyJwkBase64Url()), Is.True);
            Assert.That(Es384.IsSameKey(signed.Signatures[0].PublicKeyJwkBase64Url, keys["odin.valhalla.com"].key.PublicKeyJwkBase64Url()), Is.True);

            // Signing the same envelope again with the fixed keys gives signatures that verify (not the same bytes: ECDSA is random)
            var again = new SignedEnvelope { Envelope = signed.Envelope };
            foreach (var signature in signed.Signatures)
            {
                var (pwd, key) = keys[signature.Identity.DomainName];
                again.CreateEnvelopeSignature(signature.Identity, pwd, key, signature.Role);
            }

            var (notariusPwd, notariusKey) = keys["notarius.odin.earth"];
            await again.SignNotariusPublicusAsync(signed.NotariusPublicus[0].Identity, notariusPwd, notariusKey, Vectors.KeyCheck());

            var result = again.CheckIntact();
            Assert.That(result.Problem, Is.Null);
            Assert.That(result.Complete, Is.True);
            Assert.That(again.Signatures.Select(s => s.DataHash), Is.All.EqualTo(signed.Signatures[0].DataHash));
        }
    }
}
