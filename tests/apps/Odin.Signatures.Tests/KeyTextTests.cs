using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using Odin.Core;
using static Odin.Signatures.Tests.TestHelpers;

namespace Odin.Signatures.Tests
{
    /// <summary>
    /// The text of a key. PublicKeyJwkBase64Url is base64url without padding in the one spelling of its bytes,
    /// and so are the JWK's x and y; a JWK whose JSON holds text that is not Unicode is not a key. What is not a
    /// key is refused the same way wherever a key is read: false, a Problem, or a SignedEnvelopeException.
    /// </summary>
    public class KeyTextTests
    {
        private const string NotAKey = "needs a public key on P-384";

        private static readonly byte[] Data = Encoding.UTF8.GetBytes("what is signed");

        // One key for all the tests: no test changes it. Its x and y each hold a - or a _ (most keys' do), so
        // each has another text in the standard alphabet
        private static readonly Party Signer = NewSigner();
        private static readonly string X = Coordinates(Signer.Key).x;
        private static readonly string Y = Coordinates(Signer.Key).y;

        private static Party NewSigner()
        {
            while (true)
            {
                var party = new Party("odin.valhalla.com");
                var (x, y) = Coordinates(party.Key);
                if (InTheStandardAlphabet(x) != x && InTheStandardAlphabet(y) != y)
                    return party;
            }
        }

        //
        // Where a key text is read, and how each place refuses a text that is not a key
        //

        private static readonly Dictionary<string, Action<string>> Readers = new()
        {
            { "IsPublicKey", keyText => Assert.That(Es384.IsPublicKey(keyText), Is.False) },
            {
                "IsSameKey", keyText =>
                {
                    Assert.That(Es384.IsSameKey(keyText, keyText), Is.False, "with itself");
                    Assert.That(Es384.IsSameKey(keyText, Signer.Jwk), Is.False, "with the key, first");
                    Assert.That(Es384.IsSameKey(Signer.Jwk, keyText), Is.False, "with the key, second");
                }
            },
            // A good signature by the key the text stands for, where it stands for one
            { "Verify", keyText => Assert.That(Es384.Verify(keyText, Data, Es384.Sign(Signer.Pwd, Signer.Key, Data)), Is.False) },
            {
                "PlainPublicKeyJwkBase64Url", keyText =>
                    Assert.That(() => Es384.PlainPublicKeyJwkBase64Url(keyText), Throws.TypeOf<SignedEnvelopeException>())
            },
            {
                "SignatureData.Prepare", keyText =>
                    Assert.That(() => SignatureData.Prepare(Data, Signer.Identity, keyText),
                        Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(NotAKey))
            },
            {
                "PrepareEnvelopeSignature", keyText =>
                    Assert.That(() => NewEnvelope().PrepareEnvelopeSignature(Signer.Identity, keyText),
                        Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(NotAKey))
            },
            {
                // A document that is good but for the key text: the signature is the signer's, over the
                // signature object as it is written, key text and all
                "Deserialize", keyText =>
                    Assert.That(() => SignedEnvelope.Deserialize(ADocumentWhoseSignatureCarries(keyText)),
                        Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(NotAKey))
            },
            {
                "CheckIntact", keyText =>
                {
                    var result = SignedWithItsKeyTextSetTo(keyText).CheckIntact();
                    Assert.That(result.Problem, Does.Contain(NotAKey));
                    Assert.That(result.Intact, Is.False);
                }
            },
            {
                "CheckKeysConfirmedAsync", keyText =>
                    Assert.That(async () => await SignedWithItsKeyTextSetTo(keyText).CheckKeysConfirmedAsync(KeysOf(Signer)),
                        Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(NotAKey))
            },
            {
                "GetCompactSortedJson", keyText =>
                    Assert.That(() => SignedWithItsKeyTextSetTo(keyText).GetCompactSortedJson(),
                        Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains(NotAKey))
            }
        };

        public static IEnumerable<string> ReaderNames() => Readers.Keys;

        private static SignedEnvelope NewEnvelope()
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");
            envelope.AddContent("document.bin", new byte[] { 1, 2, 3 });
            return new SignedEnvelope { Envelope = envelope };
        }

        private static string ADocumentWhoseSignatureCarries(string keyText)
        {
            var tree = Tree(NewEnvelope());
            var signature = SignedByHand(Signer.Identity.DomainName, Signer.Pwd, Signer.Key, CanonicalJson.Serialize(Envelope(tree)),
                Iso(DateTimeOffset.UtcNow), sign: false);
            signature["PublicKeyJwkBase64Url"] = keyText;
            signature["Signature"] = Convert.ToBase64String(Es384.Sign(Signer.Pwd, Signer.Key, CanonicalJson.Serialize(signature)));
            SignaturesOf(tree).Add(signature);
            return CanonicalJson.SerializeToString(tree);
        }

        // The members of a signature are the caller's to set
        private static SignedEnvelope SignedWithItsKeyTextSetTo(string keyText)
        {
            var signed = NewEnvelope();
            Sign(signed, Signer);
            Assert.That(signed.CheckIntact().Problem, Is.Null);
            signed.Signatures[0].PublicKeyJwkBase64Url = keyText;
            return signed;
        }

        [Test]
        public void TheDocumentTheseTestsWriteIsGoodWhenItsKeyTextIs()
        {
            foreach (var keyText in new[] { Signer.Jwk, Base64UrlEncoder.Encode(BrowserJwk(X, Y)), Base64UrlEncoder.Encode(JwkWithAKid(X, Y)) })
            {
                var signed = SignedEnvelope.Deserialize(ADocumentWhoseSignatureCarries(keyText));
                Assert.That(signed.CheckIntact().Problem, Is.Null);
                Assert.That(signed.Signatures[0].PublicKeyJwkBase64Url, Is.EqualTo(keyText), "the text is kept as it is");
            }
        }

        //
        // A JWK that holds half of a surrogate pair as an escape. It is JSON a parser takes, and its text is
        // not Unicode: reading the text is what fails. The escape is put together here, so that no tool on
        // the way turns it into the character.
        //

        private static readonly string HalfAPair = "\\" + "u" + 0xD800.ToString("x4");

        private static readonly Dictionary<string, string> JwksWithHalfAPair = new()
        {
            { "in x", "{\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"" + HalfAPair + "\",\"y\":\"AA\"}" },
            { "in kty", "{\"kty\":\"" + HalfAPair + "\"}" },
            { "in the name of a member", "{\"kty\":\"EC\",\"" + HalfAPair + "\":1}" }
        };

        public static IEnumerable<string> HalfAPairPlaces() => JwksWithHalfAPair.Keys;

        [Test]
        public void AJwkThatHoldsHalfASurrogatePairIsNotAKey(
            [ValueSource(nameof(HalfAPairPlaces))] string place, [ValueSource(nameof(ReaderNames))] string reader)
        {
            var jwk = JwksWithHalfAPair[place];
            Assert.That(jwk, Does.Contain("\\" + "ud800"), "the JWK holds the escape, six characters, not the character");
            Assert.That(jwk, Is.EqualTo(Encoding.ASCII.GetString(Encoding.ASCII.GetBytes(jwk))), "and is ASCII");

            Readers[reader](Base64UrlEncoder.Encode(jwk));
        }

        //
        // The JWK is JSON by the format's own rules, the members that are not used included. Each of these is
        // the signer's good key with one thing in it that the format's reader refuses.
        //

        private static string GoodJwkWith(string before, string after) =>
            "{" + before + "\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"" + X + "\",\"y\":\"" + Y + "\"" + after + "}";

        private static readonly Dictionary<string, string> JwksTheFormatDoesNotRead = new()
        {
            { "half a pair in a member that is not used", GoodJwkWith("", ",\"note\":\"" + HalfAPair + "\"") },
            { "half a pair in the name of the first member", GoodJwkWith("\"" + HalfAPair + "\":1,", "") },
            { "half a pair in the name of the last member", GoodJwkWith("", ",\"" + HalfAPair + "\":1") },
            { "x twice", GoodJwkWith("", ",\"x\":\"" + X + "\"") },
            { "a member that is not used twice", GoodJwkWith("\"ext\":true,", ",\"ext\":true") },
            { "null", GoodJwkWith("", ",\"use\":null") },
            { "a decimal", GoodJwkWith("", ",\"n\":1.5") }
        };

        public static IEnumerable<string> NotReadPlaces() => JwksTheFormatDoesNotRead.Keys;

        [Test]
        public void AJwkTheFormatsReaderRefusesIsNotAKey(
            [ValueSource(nameof(NotReadPlaces))] string place, [ValueSource(nameof(ReaderNames))] string reader)
        {
            Assert.That(Es384.IsPublicKey(KeyText(GoodJwkWith("", ""))), Is.True, "the key is good without the addition");

            Readers[reader](KeyText(JwksTheFormatDoesNotRead[place]));
        }

        //
        // A JWK with a "d" member holds the private key: it is what exportKey("jwk", privateKey) gives in a
        // browser. Each of these is the signer's good key, as the one before it shows, with its d beside it.
        //

        private static readonly string D = PrivateScalar(Signer.Pwd, Signer.Key);

        private static readonly Dictionary<string, (string publicJwk, string withD)> JwksWithTheirPrivateKey = new()
        {
            { "as a browser exports the private key", (BrowserJwk(X, Y), BrowserPrivateJwk(X, Y, D)) },
            { "d after the four members", (GoodJwkWith("", ""), GoodJwkWith("", ",\"d\":\"" + D + "\"")) },
            { "d before the four members", (GoodJwkWith("", ""), GoodJwkWith("\"d\":\"" + D + "\",", "")) },
            { "a d that is no key", (GoodJwkWith("", ""), GoodJwkWith("", ",\"d\":true")) }
        };

        public static IEnumerable<string> PrivateKeyPlaces() => JwksWithTheirPrivateKey.Keys;

        [Test]
        public void AJwkThatHoldsThePrivateKeyIsNotAPublicKey(
            [ValueSource(nameof(PrivateKeyPlaces))] string place, [ValueSource(nameof(ReaderNames))] string reader)
        {
            var (publicJwk, withD) = JwksWithTheirPrivateKey[place];
            Assert.That(Es384.IsSameKey(KeyText(publicJwk), Signer.Jwk), Is.True, "without its d it is the signer's key");
            Assert.That(withD, Does.Contain("\"d\":"));

            Readers[reader](KeyText(withD));
        }

        [Test]
        public void AJwkThatIsNotUtf8IsNotAKey([ValueSource(nameof(ReaderNames))] string reader)
        {
            var bytes = Encoding.ASCII.GetBytes(GoodJwkWith("", ",\"note\":\"?\""));
            bytes[Array.LastIndexOf(bytes, (byte)'?')] = 0xFF; // no UTF-8 text holds this byte

            Readers[reader](Base64UrlEncoder.Encode(bytes));
        }

        //
        // One spelling. Each is the signer's key in a text that says the same bytes another way, so the
        // spelling is all that is wrong with it. "good" is the text that is the key, "bad" the same otherwise.
        //

        private const string Base64UrlAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

        private static string KeyText(string jwk) => Base64UrlEncoder.Encode(jwk);

        // The last character of base64 whose bytes do not fill it carries bits no byte takes; here one is set
        private static string WithABitSetBeyondTheLastByte(string base64Url)
        {
            var last = Base64UrlAlphabet.IndexOf(base64Url[^1]);
            return base64Url.Substring(0, base64Url.Length - 1) + Base64UrlAlphabet[last + 1];
        }

        private static readonly Dictionary<string, (string good, string bad)> Spellings = new()
        {
            // The key text
            { "the key text with padding, one =", (KeyText(BrowserJwk(X, Y)), KeyText(BrowserJwk(X, Y)) + "=") },
            { "the key text with padding, two =", (KeyText(BrowserJwk(X, Y) + "  "), KeyText(BrowserJwk(X, Y) + "  ") + "==") },
            { "the key text in the standard alphabet", (KeyText(JwkWithAKid(X, Y)), InTheStandardAlphabet(KeyText(JwkWithAKid(X, Y)))) },
            { "the key text with whitespace in it", (KeyText(PlainJwk(X, Y)), KeyText(PlainJwk(X, Y)).Insert(64, " \t\r\n")) },
            { "the key text followed by a line break", (KeyText(PlainJwk(X, Y)), KeyText(PlainJwk(X, Y)) + "\n") },
            { "the key text with a bit set beyond its last byte", (KeyText(BrowserJwk(X, Y)), WithABitSetBeyondTheLastByte(KeyText(BrowserJwk(X, Y)))) },

            // x and y in the JWK
            { "x in the standard alphabet", (KeyText(PlainJwk(X, Y)), KeyText(PlainJwk(InTheStandardAlphabet(X), Y))) },
            { "y in the standard alphabet", (KeyText(PlainJwk(X, Y)), KeyText(PlainJwk(X, InTheStandardAlphabet(Y)))) },
            { "x with whitespace in it", (KeyText(PlainJwk(X, Y)), KeyText(PlainJwk(X.Insert(32, "    "), Y))) },
            { "y with whitespace in it", (KeyText(PlainJwk(X, Y)), KeyText(PlainJwk(X, Y.Insert(32, "    ")))) },
            { "x with padding", (KeyText(PlainJwk(X, Y)), KeyText(PlainJwk(X + "=", Y))) },
            { "y with padding", (KeyText(PlainJwk(X, Y)), KeyText(PlainJwk(X, Y + "="))) },
            { "x with padding to a whole group", (KeyText(PlainJwk(X, Y)), KeyText(PlainJwk(X + "====", Y))) },
            { "y with padding to a whole group", (KeyText(PlainJwk(X, Y)), KeyText(PlainJwk(X, Y + "===="))) }
        };

        public static IEnumerable<string> SpellingNames() => Spellings.Keys;

        [TestCaseSource(nameof(SpellingNames))]
        public void TheOneSpellingOfAKeyIsTheKey(string spelling)
        {
            var (good, bad) = Spellings[spelling];

            Assert.That(bad, Is.Not.EqualTo(good), "the case has another spelling to refuse");
            Assert.That(Es384.IsPublicKey(good), Is.True);
            Assert.That(Es384.IsSameKey(good, Signer.Jwk), Is.True);
            Assert.That(Es384.Verify(good, Data, Es384.Sign(Signer.Pwd, Signer.Key, Data)), Is.True);
        }

        [Test]
        public void AKeyInAnotherSpellingIsNotAKey(
            [ValueSource(nameof(SpellingNames))] string spelling, [ValueSource(nameof(ReaderNames))] string reader)
        {
            Readers[reader](Spellings[spelling].bad);
        }

        // What a browser writes into the JWK stays fine: other members, another member order, whitespace in the JSON
        [Test]
        public void TheJwkInsideMayStillBeWrittenAsABrowserWritesIt()
        {
            foreach (var jwk in new[] { BrowserJwk(X, Y), JwkWithAKid(X, Y), " " + BrowserJwk(X, Y).Replace(",", " ,\n") + "\n" })
            {
                var keyText = KeyText(jwk);
                Assert.That(Es384.IsPublicKey(keyText), Is.True, jwk);
                Assert.That(Es384.IsSameKey(keyText, Signer.Jwk), Is.True, jwk);
                Assert.That(Es384.PlainPublicKeyJwkBase64Url(keyText), Is.EqualTo(Signer.Jwk), jwk);
            }
        }
    }
}
