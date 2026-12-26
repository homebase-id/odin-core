using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Util;
using static Odin.Signatures.Tests.TestHelpers;

namespace Odin.Signatures.Tests
{
    /// <summary>
    /// Rule 11: instructions and attestations use the same envelope; their content is the canonical JSON of
    /// their data. The data keeps its nested objects, its types are checked, and what is written and hashed
    /// does not follow the machine's culture.
    /// </summary>
    public class InstructionAndAttestationTests
    {
        private static readonly AsciiDomainName Frodo = new AsciiDomainName("frodo.baggins.me");

        private static SortedDictionary<string, object> Address() => new SortedDictionary<string, object>
        {
            { "street", "Bag End" },
            { "city", "Hobbiton" },
            { "region", "The Shire" },
            { "postalCode", "4242" },
            { "country", "Middle Earth" },
            { "geo", new SortedDictionary<string, object> { { "smial", "Bagshot Row" }, { "number", 1 } } }
        };

        private static SortedDictionary<string, object> DataToAttest() => new SortedDictionary<string, object>
        {
            { AttestationManagement.JsonKeyLegalName, "Frodo Baggins" },
            { AttestationManagement.JsonKeyBirthdate, "1073-10-29" },
            { AttestationManagement.JsonKeyResidentialAddress, Address() }
        };

        [Test]
        public void AnInstructionIsAnEnvelopeWhoseContentIsTheCanonicalJsonOfItsData()
        {
            var (pwd, key) = NewKey();
            var instruction = InstructionSignedEnvelope.CreateInstructionAttestation(key, pwd, Frodo, DataToAttest());

            Assert.That(instruction.Envelope.Version, Is.EqualTo(1));
            Assert.That(instruction.Envelope.EnvelopeType, Is.EqualTo(EnvelopeData.EnvelopeTypeInstruction));
            Assert.That(instruction.Envelope.EnvelopeSubType, Is.EqualTo(InstructionSignedEnvelope.ENVELOPE_SUB_TYPE_ATTESTATION));
            Assert.That(instruction.CheckIntact().Problem, Is.Null);
            Assert.That(instruction.Signatures.Select(s => s.Identity.DomainName), Is.EqualTo(new[] { "frodo.baggins.me" }));

            // An instruction hashes the whole of its AdditionalInfo, as canonical JSON
            var content = instruction.Envelope.Contents.Single();
            Assert.That(content.Name, Is.EqualTo(InstructionSignedEnvelope.CONTENT_NAME));
            Assert.That(content.Matches(CanonicalJson.Serialize(instruction.Envelope.AdditionalInfo)), Is.True);

            var text = CanonicalJson.SerializeToString(instruction.Envelope.AdditionalInfo);
            Assert.That(text, Does.StartWith("{\"data\":{\"Birthdate\":\"1073-10-29\",\"LegalName\":\"Frodo Baggins\",\"ResidentialAddress\":{\"city\":\"Hobbiton\""));
            Assert.That(text, Does.Contain("\"expiration\":\"").And.Contain("\"requested\":\"").And.Contain("\"usagePolicyUrl\":\"https://frodo.baggins.me/policies/request-usage-policy\"}"));
        }

        [Test]
        public void AnInstructionSaysWhenItWasRequestedAndWhenItExpiresAsIsoText()
        {
            var (pwd, key) = NewKey();
            var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var instruction = InstructionSignedEnvelope.CreateInstructionKeyRegistration(key, pwd, Frodo, null);
            var after = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            var info = instruction.Envelope.AdditionalInfo;
            Assert.That(info.Keys, Is.EquivalentTo(new[] { "requested", "expiration", "usagePolicyUrl" }));

            // The one spelling of the envelope's own times: UTC, to the second
            Assert.That(info["requested"], Is.TypeOf<string>().And.Match(TheOneSpelling));
            Assert.That(info["expiration"], Is.TypeOf<string>().And.Match(TheOneSpelling));

            var requested = At((string)info["requested"]);
            Assert.That(requested.seconds, Is.InRange(before, after));
            Assert.That(At((string)info["expiration"]) - requested, Is.EqualTo(TimeSpan.FromDays(14)));

            // They are part of what the instruction hashes, and read back the same
            var loaded = InstructionSignedEnvelope.VerifyInstructionEnvelope(instruction.GetCompactSortedJson());
            Assert.That(loaded.Envelope.AdditionalInfo["requested"], Is.EqualTo(info["requested"]));
            Assert.That(loaded.Envelope.AdditionalInfo["expiration"], Is.EqualTo(info["expiration"]));
            Assert.That(loaded.Envelope.Contents[0].Matches(CanonicalJson.Serialize(loaded.Envelope.AdditionalInfo)), Is.True);
        }

        [Test]
        public void AnInstructionReadBackFromJsonStillMatchesItsContentAndKeepsItsNestedData()
        {
            var (pwd, key) = NewKey();
            var instruction = InstructionSignedEnvelope.CreateInstructionAttestation(key, pwd, Frodo, DataToAttest());

            var loaded = InstructionSignedEnvelope.VerifyInstructionEnvelope(instruction.GetCompactSortedJson());

            Assert.That(loaded.Envelope.Contents[0].Matches(CanonicalJson.Serialize(loaded.Envelope.AdditionalInfo)), Is.True);

            // A nested object (the address) read back from a request is whole
            var data = (SortedDictionary<string, object>)loaded.Envelope.AdditionalInfo["data"];
            var address = (SortedDictionary<string, object>)data[AttestationManagement.JsonKeyResidentialAddress];
            Assert.That(address["street"], Is.EqualTo("Bag End"));
            var geo = (SortedDictionary<string, object>)address["geo"];
            Assert.That(geo["smial"], Is.EqualTo("Bagshot Row"));
            Assert.That(geo["number"], Is.EqualTo(1L));

            // And the address from the request goes into an attestation whole
            var (authorityPwd, authorityKey) = NewKey();
            var attestation = AttestationManagement.AttestResidentialAddress(authorityKey, authorityPwd, Frodo, loaded.Envelope.GetEnvelopeId(), address);
            var attested = (SortedDictionary<string, object>)((SortedDictionary<string, object>)attestation.Envelope.AdditionalInfo["data"])[AttestationManagement.JsonKeyResidentialAddress];
            Assert.That(CanonicalJson.SerializeToString(attested), Is.EqualTo(CanonicalJson.SerializeToString(Address())));
        }

        [Test]
        public void AKeyRegistrationInstructionHasNoData()
        {
            var (pwd, key) = NewKey();
            var instruction = InstructionSignedEnvelope.CreateInstructionKeyRegistration(key, pwd, Frodo, null);

            // A member that has no value is left out, not written as null
            Assert.That(instruction.Envelope.AdditionalInfo.ContainsKey("data"), Is.False);
            Assert.That(instruction.GetCompactSortedJson(), Does.Not.Contain("null"));
            Assert.That(instruction.Envelope.EnvelopeSubType, Is.EqualTo(InstructionSignedEnvelope.ENVELOPE_SUB_TYPE_KEY_REGISTRATION));

            var loaded = InstructionSignedEnvelope.VerifyInstructionEnvelope(instruction.GetCompactSortedJson());
            Assert.That(loaded.Envelope.Contents[0].Matches(CanonicalJson.Serialize(loaded.Envelope.AdditionalInfo)), Is.True);
        }

        [Test]
        public void AnInstructionThatIsNotIntactOrNotAnInstructionIsRefused()
        {
            var (pwd, key) = NewKey();
            var instruction = InstructionSignedEnvelope.CreateInstructionAttestation(key, pwd, Frodo, DataToAttest());

            var changed = SignedEnvelope.Deserialize(instruction.GetCompactSortedJson());
            changed.Envelope.AdditionalInfo["usagePolicyUrl"] = "https://sauron.mordor.me/policy";
            Assert.That(() => InstructionSignedEnvelope.VerifyInstructionEnvelope(changed.GetCompactSortedJson()),
                Throws.ArgumentException.With.Message.Contains("Unable to verify signatures"));

            var document = new EnvelopeData(EnvelopeData.EnvelopeTypeDocument, "test");
            document.AddContent("a.txt", new byte[] { 1 });
            var signed = new SignedEnvelope { Envelope = document };
            signed.CreateEnvelopeSignature(new Odin.Core.Identity.OdinId(Frodo), pwd, key);
            Assert.That(() => InstructionSignedEnvelope.VerifyInstructionEnvelope(signed.GetCompactSortedJson()), Throws.ArgumentException);

            Assert.That(() => InstructionSignedEnvelope.VerifyInstructionEnvelope("{\"Envelope\":{}}"), Throws.ArgumentException);
        }

        [Test]
        public async Task AnInstructionCarriesNoClosure()
        {
            var (pwd, key) = NewKey();
            var instruction = InstructionSignedEnvelope.CreateInstructionKeyRegistration(key, pwd, Frodo, null);
            Assert.That(() => InstructionSignedEnvelope.VerifyInstructionEnvelope(instruction.GetCompactSortedJson()), Throws.Nothing);

            var notarius = new Party("notarius.odin.earth");
            await Close(instruction, notarius, (_, _) => Task.FromResult(true));
            Assert.That(instruction.NotariusPublicus.Count, Is.EqualTo(1));
            Assert.That(instruction.CheckIntact().Problem, Is.Null, "the closure is a good one: that there is one is all");

            Assert.That(() => InstructionSignedEnvelope.VerifyInstructionEnvelope(instruction.GetCompactSortedJson()),
                Throws.ArgumentException.With.Message.Contains("An instruction carries no closure"));

            // It is refused for having a closure before any signature is checked: one that does not verify is
            // not looked at
            instruction.NotariusPublicus[0].Signature[3] ^= 1;
            Assert.That(instruction.CheckIntact().Problem, Does.Contain("The closure of notarius.odin.earth does not verify"));
            Assert.That(() => InstructionSignedEnvelope.VerifyInstructionEnvelope(instruction.GetCompactSortedJson()),
                Throws.ArgumentException.With.Message.Contains("An instruction carries no closure"));
        }

        //
        // An instruction and an attestation have one content, with the name its builder gives it, and it is the
        // canonical JSON of what it stands for: the AdditionalInfo of an instruction, the data of an
        // attestation. Each envelope below is changed and then signed, so it is intact: the signatures say
        // nothing about this rule.
        //

        // The envelope, the name of its content and the bytes the content stands for
        private static readonly Dictionary<string, (Action<EnvelopeData, string, byte[]> change, string problem)> ContentChanges = new()
        {
            { "one bit of the hash flipped", ((envelope, _, _) => envelope.Contents[0].ContentHash[0] ^= 1, "is not the canonical JSON of") },
            { "another length", ((envelope, _, _) => envelope.Contents[0].ContentLength += 1, "is not the canonical JSON of") },
            { "another name", ((envelope, name, _) => envelope.Contents[0].Name = name.ToLowerInvariant(), "is named") },
            { "no name to speak of", ((envelope, _, _) => envelope.Contents[0].Name = "", "is named") },
            { "two contents, the second the same bytes again", ((envelope, name, bytes) => envelope.AddContent(name, bytes), "has 2 contents") },
            { "two contents, the second something else", ((envelope, _, _) => envelope.AddContent("more.txt", new byte[] { 1, 2, 3 }), "has 2 contents") }
        };

        public static IEnumerable<string> ContentChangeNames() => ContentChanges.Keys;

        // The envelope of a signed one, changed, and signed anew by the same identity with the same key
        private static SignedEnvelope SignedAnew(SignedEnvelope original, SensitiveByteArray pwd, EccFullKeyData key, Action<EnvelopeData> change)
        {
            var envelope = SignedEnvelope.Deserialize(original.GetCompactSortedJson()).Envelope;
            change(envelope);

            var signed = new SignedEnvelope { Envelope = envelope };
            signed.CreateEnvelopeSignature(original.Signatures[0].Identity, pwd, key);
            Assert.That(signed.CheckIntact().Problem, Is.Null, "it is signed as it is, so it is intact");
            return signed;
        }

        private static void VerifyInstruction(SignedEnvelope instruction) => InstructionSignedEnvelope.VerifyInstructionEnvelope(instruction.GetCompactSortedJson());

        [TestCaseSource(nameof(ContentChangeNames))]
        public void AnInstructionHasOneContentTheCanonicalJsonOfItsAdditionalInfo(string what)
        {
            var (pwd, key) = NewKey();
            var instruction = InstructionSignedEnvelope.CreateInstructionAttestation(key, pwd, Frodo, DataToAttest());
            var (change, problem) = ContentChanges[what];

            Assert.That(() => VerifyInstruction(SignedAnew(instruction, pwd, key, _ => { })), Throws.Nothing, "signed anew as it was, it is an instruction");

            var changed = SignedAnew(instruction, pwd, key,
                envelope => change(envelope, InstructionSignedEnvelope.CONTENT_NAME, CanonicalJson.Serialize(envelope.AdditionalInfo)));
            Assert.That(() => VerifyInstruction(changed),
                Throws.ArgumentException.With.Message.Contains("Not an instruction").And.Message.Contains(problem));
        }

        [Test]
        public void AnInstructionWhoseAdditionalInfoIsNotWhatItsContentStandsForIsRefused()
        {
            var (pwd, key) = NewKey();
            var instruction = InstructionSignedEnvelope.CreateInstructionAttestation(key, pwd, Frodo, DataToAttest());

            // The info says something else than the content was made of
            var changed = SignedAnew(instruction, pwd, key, envelope => envelope.AdditionalInfo["usagePolicyUrl"] = "https://sauron.mordor.me/policy");
            Assert.That(() => VerifyInstruction(changed),
                Throws.ArgumentException.With.Message.Contains("Not an instruction").And.Message.Contains("is not the canonical JSON of AdditionalInfo"));

            // There is no info for the content to stand for
            var without = SignedAnew(instruction, pwd, key, envelope => envelope.AdditionalInfo = null);
            Assert.That(() => VerifyInstruction(without),
                Throws.ArgumentException.With.Message.Contains("Not an instruction").And.Message.Contains("there is no AdditionalInfo"));
        }

        [TestCaseSource(nameof(ContentChangeNames))]
        public void AnAttestationHasOneContentTheCanonicalJsonOfTheDataAttested(string what)
        {
            var (pwd, key) = NewKey();
            var attestation = AttestationManagement.AttestResidentialAddress(key, pwd, Frodo, Guid.NewGuid().ToByteArray(), Address());
            var (change, _) = ContentChanges[what];

            Assert.That(AttestationManagement.VerifyAttestation(SignedAnew(attestation, pwd, key, _ => { })), Is.True, "signed anew as it was, it is an attestation");

            var changed = SignedAnew(attestation, pwd, key,
                envelope => change(envelope, AttestationManagement.CONTENT_NAME, CanonicalJson.Serialize(envelope.AdditionalInfo["data"])));
            Assert.That(AttestationManagement.VerifyAttestation(changed), Is.False);

            // Read from a document it is the same
            Assert.That(AttestationManagement.VerifyAttestation(SignedEnvelope.Deserialize(changed.GetCompactSortedJson())), Is.False);
        }

        [Test]
        public void AnAttestationWhoseDataIsNotWhatItsContentStandsForDoesNotVerify()
        {
            var (pwd, key) = NewKey();
            var attestation = AttestationManagement.AttestLegalName(key, pwd, Frodo, Guid.NewGuid().ToByteArray(), "Frodo Baggins");

            // The data says something else than the content was made of
            var changed = SignedAnew(attestation, pwd, key, envelope =>
                ((SortedDictionary<string, object>)envelope.AdditionalInfo["data"])[AttestationManagement.JsonKeyLegalName] = "Frodo Sackville-Baggins");
            Assert.That(AttestationManagement.VerifyAttestation(changed), Is.False);

            // There is no data for the content to stand for
            var without = SignedAnew(attestation, pwd, key, envelope => envelope.AdditionalInfo.Remove("data"));
            Assert.That(AttestationManagement.VerifyAttestation(without), Is.False);

            var noInfo = SignedAnew(attestation, pwd, key, envelope => envelope.AdditionalInfo = null);
            Assert.That(AttestationManagement.VerifyAttestation(noInfo), Is.False);

            // The data attested is an object: text is not, also when the content is the canonical JSON of that text
            var text = SignedAnew(attestation, pwd, key, envelope =>
            {
                envelope.AdditionalInfo["data"] = "Frodo Baggins";
                envelope.Contents.Clear();
                envelope.AddContent(AttestationManagement.CONTENT_NAME, CanonicalJson.Serialize("Frodo Baggins"));
            });
            Assert.That(AttestationManagement.VerifyAttestation(text), Is.False);
        }

        [Test]
        public void AnInstructionWithDataOfATypeTheEnvelopeDoesNotAllowIsNotMade()
        {
            var (pwd, key) = NewKey();
            var data = new SortedDictionary<string, object> { { "amount", 1.5 } };

            Assert.That(() => InstructionSignedEnvelope.CreateInstructionAttestation(key, pwd, Frodo, data), Throws.Exception);
        }

        [Test]
        public void AnEnvelopeOfAnotherTypeIsNotAnAttestation()
        {
            var (pwd, key) = NewKey();
            var attestation = AttestationManagement.AttestResidentialAddress(key, pwd, Frodo, Guid.NewGuid().ToByteArray(), Address());

            Assert.That(AttestationManagement.VerifyAttestation(SignedAnew(attestation, pwd, key, _ => { })), Is.True, "signed anew as it was");

            var document = SignedAnew(attestation, pwd, key, e => e.EnvelopeType = EnvelopeData.EnvelopeTypeDocument);
            Assert.That(document.CheckIntact().Intact, Is.True, "all that differs is the type");
            Assert.That(AttestationManagement.VerifyAttestation(document), Is.False);
        }

        [Test]
        public void AnAttestationIsAnEnvelopeWhoseContentIsTheCanonicalJsonOfTheDataAttested()
        {
            var (pwd, key) = NewKey();
            var attestationId = Guid.NewGuid().ToByteArray();
            var attestation = AttestationManagement.AttestResidentialAddress(key, pwd, Frodo, attestationId, Address());

            Assert.That(attestation.Envelope.Version, Is.EqualTo(1));
            Assert.That(attestation.Envelope.EnvelopeType, Is.EqualTo(EnvelopeData.EnvelopeTypeAttestation));
            Assert.That(AttestationManagement.VerifyAttestation(attestation), Is.True);
            Assert.That(attestation.Signatures.Select(s => s.Identity.DomainName), Is.EqualTo(new[] { AttestationManagement.AUTHORITY_IDENTITY }));
            Assert.That(attestation.Envelope.AdditionalInfo["attestationId"], Is.EqualTo(attestationId.ToBase64()));

            // An attestation hashes the data attested, the member "data" of its AdditionalInfo, as canonical JSON
            var content = attestation.Envelope.Contents.Single();
            Assert.That(content.Name, Is.EqualTo(AttestationManagement.CONTENT_NAME));
            var data = attestation.Envelope.AdditionalInfo["data"];
            Assert.That(content.Matches(CanonicalJson.Serialize(data)), Is.True);
            Assert.That(CanonicalJson.SerializeToString(data), Is.EqualTo(
                "{\"ResidentialAddress\":{\"city\":\"Hobbiton\",\"country\":\"Middle Earth\",\"geo\":{\"number\":1,\"smial\":\"Bagshot Row\"}," +
                "\"postalCode\":\"4242\",\"region\":\"The Shire\",\"street\":\"Bag End\"}}"));

            // And the same after it has been written and read
            var loaded = SignedEnvelope.Deserialize(attestation.GetCompactSortedJson());
            Assert.That(AttestationManagement.VerifyAttestation(loaded), Is.True);
            Assert.That(loaded.Envelope.Contents[0].Matches(CanonicalJson.Serialize(loaded.Envelope.AdditionalInfo["data"])), Is.True);
        }

        [Test]
        public void AnAttestationThatWasChangedDoesNotVerify()
        {
            var (pwd, key) = NewKey();
            var attestation = AttestationManagement.AttestLegalName(key, pwd, Frodo, Guid.NewGuid().ToByteArray(), "Frodo Baggins");
            Assert.That(AttestationManagement.VerifyAttestation(attestation), Is.True);

            ((SortedDictionary<string, object>)attestation.Envelope.AdditionalInfo["data"])[AttestationManagement.JsonKeyLegalName] = "Frodo Sackville-Baggins";

            Assert.That(AttestationManagement.VerifyAttestation(attestation), Is.False);
        }

        [Test]
        public void AnAttestationChecksTheTypesOfItsData()
        {
            // The type check of the data decides: a value of a type the envelope does not allow is refused
            var (pwd, key) = NewKey();
            var address = Address();
            address["since"] = DateTime.UnixEpoch;

            Assert.That(() => AttestationManagement.AttestResidentialAddress(key, pwd, Frodo, Guid.NewGuid().ToByteArray(), address),
                Throws.ArgumentException);

            address["since"] = 1418.5; // no decimals
            Assert.That(() => AttestationManagement.AttestResidentialAddress(key, pwd, Frodo, Guid.NewGuid().ToByteArray(), address),
                Throws.ArgumentException);

            address["since"] = "1418";
            Assert.That(() => AttestationManagement.AttestResidentialAddress(key, pwd, Frodo, Guid.NewGuid().ToByteArray(), address), Throws.Nothing);
        }

        [TestCase("th-TH")] // Buddhist calendar: the year 2020 is 2563
        [TestCase("ar-SA")] // Um Al Qura calendar
        [TestCase("da-DK")]
        public void ABirthdateIsWrittenTheSameUnderEveryCulture(string culture)
        {
            // The date is written with the invariant culture, whatever the machine's is
            var (pwd, key) = NewKey();
            var saved = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo(culture);
                var attestation = AttestationManagement.AttestBirthdate(key, pwd, Frodo, Guid.NewGuid().ToByteArray(), new DateOnly(2020, 10, 24));

                var data = (SortedDictionary<string, object>)attestation.Envelope.AdditionalInfo["data"];
                Assert.That(data[AttestationManagement.JsonKeyBirthdate], Is.EqualTo("2020-10-24"));
                Assert.That(attestation.Envelope.Contents[0].Matches(Encoding.UTF8.GetBytes("{\"Birthdate\":\"2020-10-24\"}")), Is.True);
                Assert.That(attestation.Envelope.AdditionalInfo["issued"], Does.Match("^20[0-9][0-9]-[01][0-9]-[0-3][0-9]$"));
                Assert.That(attestation.Envelope.AdditionalInfo["expiration"], Does.Match("^20[0-9][0-9]-[01][0-9]-[0-3][0-9]$"));
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        }

        [Test]
        public void WhatAnInstructionHashesDoesNotFollowTheCulture()
        {
            // The hashed text is canonical JSON, which does not follow the machine's language settings
            var (pwd, key) = NewKey();
            var saved = CultureInfo.CurrentCulture;
            try
            {
                var data = new SortedDictionary<string, object> { { "count", -1234567 }, { "big", 9007199254740991L }, { "yes", true } };

                CultureInfo.CurrentCulture = new CultureInfo("da-DK");
                Assert.That(1.5.ToString(), Is.EqualTo("1,5"), "the test does not run under a comma culture");
                var danish = InstructionSignedEnvelope.CreateInstructionAttestation(key, pwd, Frodo, data);
                var danishJson = danish.GetCompactSortedJson();

                CultureInfo.CurrentCulture = new CultureInfo("sv-SE"); // writes the minus sign as another character
                var loaded = InstructionSignedEnvelope.VerifyInstructionEnvelope(danishJson);
                Assert.That(loaded.GetCompactSortedJson(), Is.EqualTo(danishJson));

                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                loaded = InstructionSignedEnvelope.VerifyInstructionEnvelope(danishJson);
                Assert.That(loaded.GetCompactSortedJson(), Is.EqualTo(danishJson));
                Assert.That(CanonicalJson.SerializeToString(loaded.Envelope.AdditionalInfo["data"]),
                    Is.EqualTo("{\"big\":9007199254740991,\"count\":-1234567,\"yes\":true}"));
                Assert.That(loaded.Envelope.Contents[0].Matches(CanonicalJson.Serialize(loaded.Envelope.AdditionalInfo)), Is.True);
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        }
    }
}
