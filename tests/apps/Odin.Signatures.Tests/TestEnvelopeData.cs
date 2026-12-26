using NUnit.Framework;
using Odin.Core.Cryptography.Crypto;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Core.Util;
using NUnit.Framework.Legacy;
using Odin.Signatures;
using Odin.Core.Cryptography.Data;
using Odin.Core.Time;
using static Odin.Signatures.Tests.TestHelpers;

namespace Odin.Tests
{
    public class EnvelopeDataTests
    {
        /// <summary>
        /// Example of how to use Envelope and Signature and SignedEnvelope.
        /// This is the biggest example including two signatories (each independent)
        /// rounded off by a Notary Public that has verified each signature and signed
        /// the whole document.
        /// </summary>
        [Test]
        public async Task Envelope_Signature_Example()
        {
            // Let's say we have a document (possibly a file)
            byte[] document = new byte[] { 1, 2, 3, 4, 5 };
            // We want some additional information in the envelope
            var additionalInfo = new SortedDictionary<string, object> { { "title", "test document" }, { "serialno", 42 } };

            // Create an Envelope for this document
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");
            envelope.SetAdditionalInfo(additionalInfo);
            envelope.AddContent("document.bin", document);

            // Create an identity and keys needed
            OdinId testIdentity = new OdinId("odin.valhalla.com");
            SensitiveByteArray testKeyPwd = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
            EccFullKeyData testEccKey = new EccFullKeyData(testKeyPwd, EccKeySize.P384, 1);

            var signedEnvelope = new SignedEnvelope() { Envelope = envelope };

            //  Now let's sign the envelope.
            signedEnvelope.CreateEnvelopeSignature(testIdentity, testKeyPwd, testEccKey);

            // Create a second identity and keys needed
            OdinId testIdentity2 = new OdinId("thor.valhalla.com");
            SensitiveByteArray testKeyPwd2 = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
            EccFullKeyData testEccKey2 = new EccFullKeyData(testKeyPwd2, EccKeySize.P384, 1);

            //  Now let's sign the envelope with the second signature.
            signedEnvelope.CreateEnvelopeSignature(testIdentity2, testKeyPwd2, testEccKey2);

            // Create a notary public identity and keys needed
            OdinId testIdentity3 = new OdinId("notarius.publicus.com");
            SensitiveByteArray testKeyPwd3 = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
            EccFullKeyData testEccKey3 = new EccFullKeyData(testKeyPwd3, EccKeySize.P384, 1);

            // The notary closes the envelope. Before it does, it checks every signature and asks whether each
            // key is that identity's signing key; here the answer comes from the keys made above.
            var signingKeys = new Dictionary<string, string>
            {
                { "odin.valhalla.com", testEccKey.PublicKeyJwkBase64Url() },
                { "thor.valhalla.com", testEccKey2.PublicKeyJwkBase64Url() },
                { "notarius.publicus.com", testEccKey3.PublicKeyJwkBase64Url() }
            };
            SigningKeyCheck isSigningKeyOf = (identity, publicKeyJwkBase64Url) =>
                Task.FromResult(Es384.IsSameKey(signingKeys[identity.DomainName], publicKeyJwkBase64Url));

            await signedEnvelope.SignNotariusPublicusAsync(testIdentity3, testKeyPwd3, testEccKey3, isSigningKeyOf);

            // Checking gives two results: is it intact, and are the keys confirmed
            var intact = signedEnvelope.CheckIntact();
            Assert.That(intact.Problem, Is.Null);
            Assert.That(intact.Intact, Is.True);
            var keys = await signedEnvelope.CheckKeysConfirmedAsync(isSigningKeyOf);
            Assert.That(keys.KeysConfirmed, Is.True);

            // Anyone who holds the envelope and the document can check the document against it
            Assert.That(signedEnvelope.Envelope.Contents[0].Matches(document), Is.True);

            string s = signedEnvelope.GetCompactSortedJson();
            Assert.That(SignedEnvelope.Deserialize(s).CheckIntact().Problem, Is.Null);
        }


        [Test]
        public void VerifiedIdentityExperiment()
        {
            var pwd = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
            var eccKey = new EccFullKeyData(pwd, EccKeySize.P384, 1);
            var frodoPuny = new AsciiDomainName("frodo.baggins.me");
            var attestationId = Guid.NewGuid().ToByteArray();

            var attestation = AttestationManagement.AttestHuman(eccKey, pwd, frodoPuny, attestationId);
            if (AttestationManagement.VerifyAttestation(attestation) != true)
                throw new Exception("Humaaaan");

            attestation = AttestationManagement.AttestNationality(eccKey, pwd, frodoPuny, attestationId, "DK");
            if (AttestationManagement.VerifyAttestation(attestation) != true)
                throw new Exception("Nationality");

            attestation = AttestationManagement.AttestEmailAddress(eccKey, pwd, frodoPuny, attestationId, "frodo@baggins.me");
            if (AttestationManagement.VerifyAttestation(attestation) != true)
                throw new Exception("Email");

            attestation = AttestationManagement.AttestBirthdate(eccKey, pwd, frodoPuny, attestationId, DateOnly.FromDateTime(new DateTime(2020,10,24)));
            if (AttestationManagement.VerifyAttestation(attestation) != true)
                throw new Exception("Birthdate");

            attestation = AttestationManagement.AttestLegalName(eccKey, pwd, frodoPuny, attestationId, "Frodo Baggins");
            if (AttestationManagement.VerifyAttestation(attestation) != true)
                throw new Exception("Legal Name");

            attestation = AttestationManagement.AttestSubsetLegalName(eccKey, pwd, frodoPuny, attestationId, "F. Baggins");
            if (AttestationManagement.VerifyAttestation(attestation) != true)
                throw new Exception("Subset Legal Name");

            string s = attestation.GetCompactSortedJson(); // For michael to look at

            attestation = AttestationManagement.AttestPhoneNumber(eccKey, pwd, frodoPuny, attestationId, "+45 12345678");
            if (AttestationManagement.VerifyAttestation(attestation) != true)
                throw new Exception("Phone number");

            var address = new SortedDictionary<string, object>
            {
                { "street", "Bag End" },
                { "city", "Hobbiton" },
                { "region", "The Shire" },
                { "postalCode", "4242" },
                { "country", "Middle Earth" }
            };
            attestation = AttestationManagement.AttestResidentialAddress(eccKey, pwd, frodoPuny, attestationId, address);
            if (AttestationManagement.VerifyAttestation(attestation) != true)
                throw new Exception("Address");
        }


        [Test]
        public void AddContent_WithByteArray_CorrectlyInitializesProperties()
        {
            // Arrange
            byte[] document = new byte[] { 1, 2, 3, 4, 5 };
            var additionalInfo = new SortedDictionary<string, object> { { "title", "test document" }, { "serialno", 7 } };
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");

            // Act
            envelope.SetAdditionalInfo(additionalInfo);
            var content = envelope.AddContent("document.bin", document);

            // Assert
            Assert.That(envelope.Contents, Is.EqualTo(new[] { content }));
            Assert.That(content.Name, Is.EqualTo("document.bin"));
            ClassicAssert.IsNotNull(content.ContentHash);
            Assert.That(content.ContentNonce.Length, Is.EqualTo(32));
            ClassicAssert.AreEqual(HashUtil.SHA256Algorithm, content.ContentHashAlgorithm);
            ClassicAssert.IsNotNull(envelope.TimeStamp);
            ClassicAssert.AreEqual(document.Length, content.ContentLength);
            ClassicAssert.AreEqual(additionalInfo, envelope.AdditionalInfo);
            Assert.That(envelope.Version, Is.EqualTo(1));
            Assert.That(envelope.FindProblem(), Is.Null);
        }

        [Test]
        public void AddContent_WithByteArray_CorrectlyInitializesProperties2()
        {
            // Arrange
            byte[] document = new byte[] { 1, 2, 3, 4, 5 };
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");

            // Act
            var content = envelope.AddContent("document.bin", document);

            // Assert
            ClassicAssert.IsNotNull(content.ContentHash);
            ClassicAssert.IsNotNull(content.ContentNonce);
            ClassicAssert.AreEqual(HashUtil.SHA256Algorithm, content.ContentHashAlgorithm);
            ClassicAssert.IsNotNull(envelope.TimeStamp);
            ClassicAssert.AreEqual(document.Length, content.ContentLength);
            ClassicAssert.AreEqual(null, envelope.AdditionalInfo);
            ClassicAssert.AreEqual(null, envelope.Signers);
        }

        [Test]
        public void AddContent_WithFileName_CorrectlyInitializesProperties()
        {
            // Arrange
            string fileName = Path.GetTempFileName();
            File.WriteAllBytes(fileName, new byte[] { 1, 2, 3, 4, 5 });
            var additionalInfo = new SortedDictionary<string, object> { { "title", "test document" }, { "author", "Odin" } };
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");

            // Act
            envelope.SetAdditionalInfo(additionalInfo);
            var content = envelope.AddContentFromFile(fileName);

            // Assert
            Assert.That(content.Name, Is.EqualTo(Path.GetFileName(fileName)));
            ClassicAssert.IsNotNull(content.ContentHash);
            ClassicAssert.IsNotNull(content.ContentNonce);
            ClassicAssert.AreEqual(HashUtil.SHA256Algorithm, content.ContentHashAlgorithm);
            ClassicAssert.IsNotNull(envelope.TimeStamp);
            ClassicAssert.AreEqual(new FileInfo(fileName).Length, content.ContentLength);
            ClassicAssert.AreEqual(additionalInfo, envelope.AdditionalInfo);
            using (var stream = File.OpenRead(fileName))
                Assert.That(content.Matches(stream), Is.True);

            // Clean up
            File.Delete(fileName);
        }

        //
        // Rule 1: an envelope describes one or more contents. A content is one stream of bytes with its
        // name, hash and length.
        //

        [Test]
        public void AnEnvelopeDescribesOneOrMoreContents()
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeContract, "sale");
            Assert.That(envelope.FindProblem(), Does.Contain("at least one"));
            Assert.That(() => envelope.GetCanonicalJson(), Throws.TypeOf<SignedEnvelopeException>());

            var contract = Encoding.UTF8.GetBytes("We agree.");
            var photo = new byte[100_000];
            Random.Shared.NextBytes(photo);
            envelope.AddContent("contract.txt", contract);
            using (var stream = new MemoryStream(photo))
                envelope.AddContent("boat.jpg", stream);

            Assert.That(envelope.FindProblem(), Is.Null);
            Assert.That(envelope.Contents.Select(c => c.Name), Is.EqualTo(new[] { "contract.txt", "boat.jpg" }));
            Assert.That(envelope.Contents.Select(c => c.ContentLength), Is.EqualTo(new[] { 9L, 100_000L }));
            Assert.That(envelope.Contents[0].ContentNonce, Is.Not.EqualTo(envelope.Contents[1].ContentNonce), "one nonce per content");
        }

        [Test]
        public void AContentsHashIsSha256OverItsNonceFollowedByItsBytes()
        {
            var bytes = Encoding.UTF8.GetBytes("We agree.");
            var content = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, null).AddContent("contract.txt", bytes);

            Assert.That(content.ContentHash, Is.EqualTo(SHA256.HashData(content.ContentNonce.Concat(bytes).ToArray())));
            Assert.That(content.ContentHashAlgorithm, Is.EqualTo("SHA-256"));
        }

        [Test]
        public void TheSameBytesGetADifferentHashInEachEnvelope()
        {
            var bytes = Encoding.UTF8.GetBytes("We agree.");
            var one = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, null).AddContent("contract.txt", bytes);
            var other = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, null).AddContent("contract.txt", bytes);

            Assert.That(one.ContentHash, Is.Not.EqualTo(other.ContentHash));
        }

        [Test]
        public void AStreamOfBytesIsCheckedAgainstItsContentEntry()
        {
            var bytes = new byte[20_000];
            Random.Shared.NextBytes(bytes);
            var content = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, null).AddContent("photo.jpg", bytes);

            using (var same = new MemoryStream(bytes))
                Assert.That(content.Matches(same), Is.True);
            Assert.That(content.Matches(bytes), Is.True);

            var oneByteChanged = (byte[])bytes.Clone();
            oneByteChanged[19_999] ^= 1;
            using (var changed = new MemoryStream(oneByteChanged))
                Assert.That(content.Matches(changed), Is.False);

            Assert.That(content.Matches(bytes.Take(19_999).ToArray()), Is.False, "a byte short");
            Assert.That(content.Matches(bytes.Append((byte)0).ToArray()), Is.False, "a byte long");
            Assert.That(content.Matches(Array.Empty<byte>()), Is.False);

            // An entry that states another length for the same hash is not a match either
            content.ContentLength++;
            Assert.That(content.Matches(bytes), Is.False);
        }

        [Test]
        public void AnEmptyDocumentIsAContentToo()
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, null);
            var content = envelope.AddContent("empty.txt", Array.Empty<byte>());

            Assert.That(content.ContentLength, Is.EqualTo(0));
            Assert.That(content.Matches(Array.Empty<byte>()), Is.True);
            Assert.That(envelope.FindProblem(), Is.Null);
        }

        // What is wrong with an envelope, and what the problem reported for it says
        private static readonly Dictionary<string, (Action<EnvelopeData> make, string problem)> Flaws = new()
        {
            { "no content", (e => e.Contents.Clear(), "The envelope has no Contents") },
            { "content without a name", (e => e.Contents[0].Name = null, "Contents[0] has no Name") },
            { "unknown content hash algorithm", (e => e.Contents[0].ContentHashAlgorithm = "SHA-1", "Contents[0] has the ContentHashAlgorithm SHA-1") },
            { "short nonce", (e => e.Contents[0].ContentNonce = new byte[16], "Contents[0] needs a ContentNonce of 32 bytes") },
            { "short hash", (e => e.Contents[0].ContentHash = new byte[20], "Contents[0] needs a ContentHash of 32 bytes") },
            { "negative length", (e => e.Contents[0].ContentLength = -1, "Contents[0] has a ContentLength that is not a length") },
            { "unknown version", (e => e.Version = 3, "The envelope has the version 3") },
            { "version 0", (e => e.Version = 0, "The envelope has the version 0") },
            { "no type", (e => e.EnvelopeType = null, "The envelope has no EnvelopeType") },
            { "empty signers list", (e => e.Signers = new List<OdinId>(), "The Signers list is empty") },
            {
                "a signer twice",
                (e => e.Signers = new List<OdinId> { new OdinId("odin.valhalla.com"), new OdinId("odin.valhalla.com") }, "The Signers list names an identity twice")
            },
            { "a decimal in the info", (e => e.AdditionalInfo = new SortedDictionary<string, object> { { "price", 1500.5 } }, "$.AdditionalInfo.price is a Double") },
            { "half a surrogate pair in the subtype", (e => e.EnvelopeSubType = ((char)0xD800).ToString(), "$.EnvelopeSubType holds text that is not valid Unicode") }
        };

        public static IEnumerable<string> FlawNames() => Flaws.Keys;

        [TestCaseSource(nameof(FlawNames))]
        public void AnEnvelopeTheFormatDoesNotAllowIsNotSigned(string flaw)
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");
            envelope.AddContent("document.bin", new byte[] { 1, 2, 3 });
            Assert.That(envelope.FindProblem(), Is.Null);

            var (make, problem) = Flaws[flaw];
            make(envelope);

            Assert.That(envelope.FindProblem(), Does.Contain(problem));
            Assert.That(() => envelope.GetCanonicalJson(), Throws.TypeOf<SignedEnvelopeException>());

            var pwd = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
            var signed = new SignedEnvelope { Envelope = envelope };
            Assert.That(() => signed.CreateEnvelopeSignature(new OdinId("odin.valhalla.com"), pwd, new EccFullKeyData(pwd, EccKeySize.P384, 1)),
                Throws.TypeOf<SignedEnvelopeException>());

            // Not "nobody has signed", which any envelope without a signature is told
            Assert.That(signed.Signatures, Is.Empty);
            Assert.That(signed.CheckIntact().Problem, Does.Contain(problem));
        }

        //
        // The ID the services tell envelopes apart by is the nonce of the first content. An envelope without
        // one has no ID, and says so.
        //

        [Test]
        public void TheEnvelopeIdIsTheNonceOfTheFirstContent()
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");
            var first = envelope.AddContent("one.bin", new byte[] { 1 });
            envelope.AddContent("two.bin", new byte[] { 2 });

            Assert.That(envelope.GetEnvelopeId(), Is.EqualTo(first.ContentNonce));
        }

        private static readonly Dictionary<string, Action<EnvelopeData>> WaysToHaveNoFirstContent = new()
        {
            { "an empty list", e => e.Contents = new List<EnvelopeContent>() },
            { "no list", e => e.Contents = null },
            { "a first entry that is missing", e => e.Contents = new List<EnvelopeContent> { null } }
        };

        public static IEnumerable<string> NoFirstContentNames() => WaysToHaveNoFirstContent.Keys;

        [TestCaseSource(nameof(NoFirstContentNames))]
        public void AnEnvelopeWithoutAFirstContentHasNoId(string how)
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");
            WaysToHaveNoFirstContent[how](envelope);

            Assert.That(() => envelope.GetEnvelopeId(),
                Throws.TypeOf<SignedEnvelopeException>().With.Message.Contains("has no first content, so it has no ID"));
        }

        //
        // Rule 9, the values: text, whole numbers, true/false, objects and lists. No decimals; an amount goes
        // in as text. The type check of the free-form info runs when the info is set.
        //

        [Test]
        public void TheFreeFormInfoTakesTextWholeNumbersTrueFalseObjectsAndLists()
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeContract, "sale");
            var info = new SortedDictionary<string, object>
            {
                { "title", "Sale of a boat" },
                { "price", "1500.00 EUR" }, // an amount goes in as text
                { "pages", 12 },
                { "sizeInBytes", 48213L },
                { "final", true },
                { "parties", new List<object> { "odin.valhalla.com", "thor.valhalla.com" } },
                { "boat", new SortedDictionary<string, object> { { "name", "Skíðblaðnir" }, { "berths", 4 } } }
            };

            Assert.That(() => envelope.SetAdditionalInfo(info), Throws.Nothing);
            envelope.AddContent("contract.pdf", new byte[] { 1 });
            Assert.That(envelope.FindProblem(), Is.Null);
        }

        private static readonly object[] BadInfoValues =
        {
            1500.5, 1500.5m, 1.5f, DateTime.UnixEpoch, Guid.Empty,
            new SortedDictionary<string, object> { { "nested", 0.5 } },
            new List<object> { "fine", 0.5 }
        };

        [TestCaseSource(nameof(BadInfoValues))]
        public void TheTypeCheckOfTheFreeFormInfoRunsOnCreating(object value)
        {
            var info = new SortedDictionary<string, object> { { "title", "fine" }, { "value", value } };

            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");
            Assert.That(() => envelope.SetAdditionalInfo(info), Throws.ArgumentException);
            Assert.That(envelope.AdditionalInfo, Is.Null);
        }

        // In code an object is a dictionary of string to object, and a list is an enumerable that is not a
        // dictionary and not a byte[]. A dictionary of another type and a byte[] are neither: as enumerables,
        // one with nothing in it would be signed as an empty list, []
        private static readonly Dictionary<string, object> NeitherObjectsNorLists = new()
        {
            { "an empty Dictionary<string, string>", new Dictionary<string, string>() },
            { "a Dictionary<string, string> with one entry", new Dictionary<string, string> { { "name", "Skíðblaðnir" } } },
            { "an empty JsonObject", new JsonObject() },
            { "a JsonObject with one entry", new JsonObject { ["name"] = "Skíðblaðnir" } },
            { "an empty SortedDictionary<string, long>", new SortedDictionary<string, long>() },
            { "a SortedDictionary<string, long> with one entry", new SortedDictionary<string, long> { { "berths", 4 } } },
            { "an empty byte[]", Array.Empty<byte>() },
            { "a byte[] of one byte", new byte[] { 1 } }
        };

        public static IEnumerable<string> NeitherObjectNorListNames() => NeitherObjectsNorLists.Keys;

        [TestCaseSource(nameof(NeitherObjectNorListNames))]
        public void ADictionaryOfAnotherTypeAndBytesAreNeitherAnObjectNorAList(string which)
        {
            var value = NeitherObjectsNorLists[which];
            var info = new SortedDictionary<string, object> { { "title", "fine" }, { "value", value } };

            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");
            Assert.That(() => envelope.SetAdditionalInfo(info), Throws.ArgumentException
                .With.Message.Contains($"$.value is a {value.GetType().Name}, which is neither an object nor a list")
                .And.Message.Contains("an object is an IDictionary<string, object>")
                .And.Message.Contains("a list is an enumerable that is not a dictionary and not a byte[]"));
            Assert.That(envelope.AdditionalInfo, Is.Null);
        }

        [Test]
        public void AMemberOfTheFreeFormInfoWithoutAValueIsRefused()
        {
            var info = new SortedDictionary<string, object> { { "title", null } };

            Assert.That(() => new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test").SetAdditionalInfo(info), Throws.ArgumentException);
        }

        [Test]
        public void TheFreeFormInfoIsSetOnce()
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");
            envelope.SetAdditionalInfo(new SortedDictionary<string, object> { { "title", "one" } });
            Assert.That(() => envelope.SetAdditionalInfo(new SortedDictionary<string, object> { { "title", "two" } }), Throws.ArgumentException);
        }

        //
        // The canonical JSON of an envelope: members sorted, a member without a value left out
        //

        [Test]
        public void TheCanonicalJsonOfAnEnvelope()
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeContract, "sale");
            var content = envelope.AddContent("contract.pdf", new byte[] { 1, 2, 3 });
            envelope.SetSigners(new[] { new OdinId("thor.valhalla.com"), new OdinId("odin.valhalla.com") });
            envelope.SetAdditionalInfo(new SortedDictionary<string, object> { { "title", "Sale of a boat" }, { "price", "1500.00 EUR" } });

            Assert.That(Encoding.UTF8.GetString(envelope.GetCanonicalJson()), Is.EqualTo(
                "{\"AdditionalInfo\":{\"price\":\"1500.00 EUR\",\"title\":\"Sale of a boat\"}," +
                "\"Contents\":[{\"ContentHash\":\"" + Convert.ToBase64String(content.ContentHash) + "\",\"ContentHashAlgorithm\":\"SHA-256\"," +
                "\"ContentLength\":3,\"ContentNonce\":\"" + Convert.ToBase64String(content.ContentNonce) + "\",\"Name\":\"contract.pdf\"}]," +
                "\"EnvelopeSubType\":\"sale\",\"EnvelopeType\":\"contract\"," +
                "\"Signers\":[\"thor.valhalla.com\",\"odin.valhalla.com\"]," + // a list keeps its order
                "\"TimeStamp\":\"" + Iso(envelope.TimeStamp) + "\"," +
                "\"Version\":1}"));
        }

        [Test]
        public void AMemberThatHasNoValueIsLeftOut()
        {
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, null);
            envelope.AddContent("document.bin", new byte[] { 1, 2, 3 });

            var json = Encoding.UTF8.GetString(envelope.GetCanonicalJson());

            Assert.That(json, Does.Not.Contain("null"));
            Assert.That(json, Does.Not.Contain("EnvelopeSubType").And.Not.Contain("Signers").And.Not.Contain("AdditionalInfo"));
            Assert.That(json, Does.Contain("\"Version\":1"));
        }
    }
}
