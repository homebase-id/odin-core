using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Identity;
using Odin.Core.Time;
using Odin.Core.Util;
using System;
using System.Collections.Generic;
using System.Text;

namespace Odin.Signatures
{
    public class AttestationManagement
    {
        public const string AUTHORITY_IDENTITY = "heimdallr.odin.earth";
        public const string JsonKeyIsHuman = "IsHuman";
        public const string JsonKeyLegalName = "LegalName";
        public const string JsonKeySubsetLegalName = "SubsetLegalName";
        public const string JsonKeyResidentialAddress = "ResidentialAddress";
        public const string JsonKeyEmailAddress = "EmailAddress";
        public const string JsonKeyPhoneNumber = "PhoneNumber";
        public const string JsonKeyBirthdate = "Birthdate";
        public const string JsonKeyNationality = "Nationality";

        /// <summary>
        /// The name of an attestation's one content: the canonical JSON (RFC 8785) of the data attested, the
        /// member "data" of the envelope's AdditionalInfo.
        /// </summary>
        public const string CONTENT_NAME = "AdditionalInfo.data";

        /// <summary>
        /// Whether the envelope is an attestation: intact, of the attestation type, and its one content is named
        /// <see cref="CONTENT_NAME"/> and is the canonical JSON of the data attested, the object "data" of its
        /// AdditionalInfo. This does not say whose key signed it.
        /// </summary>
        public static bool VerifyAttestation(SignedEnvelope attestation)
        {
            if (!attestation.CheckIntact().Intact || attestation.Envelope.EnvelopeType != EnvelopeData.EnvelopeTypeAttestation)
                return false;

            object data = null;
            attestation.Envelope.AdditionalInfo?.TryGetValue("data", out data);
            return attestation.Envelope.FindOneContentProblem(CONTENT_NAME, data as IDictionary<string, object>) == null;
        }

        private static SignedEnvelope Attestation(EccFullKeyData eccKey, SensitiveByteArray pwd, AsciiDomainName identity, SortedDictionary<string, object> dataToAttest, byte[] attestationId)
        {
            // There's something to sort out here
            const string VERIFYURL = "https://heimdallr.odin.earth/api/v1/verify?prpt=$signature"; // Replace $signature with the signatureBase64 when calling
            const string ATTESTATIONTYPE_PERSONALINFO = "personalInfo";
            string USAGEPOLICY_URL = $"https://{identity.DomainName}/policies/attestation-usage-policy";

            // Verify dataToAttest is not null and contains data
            if (dataToAttest == null || dataToAttest.Count == 0)
            {
                throw new ArgumentException("Invalid attestation data. Please ensure that dataToAttest contains data.");
            }

            // Let's say we have a document (possibly a file)
            // We want some additional information in the envelope. It expires five years of 365 days from today (UTC)
            var today = DateOnly.FromDateTime(UnixTimeUtc.Now().ToDateTimeOffset().UtcDateTime);
            var additionalInfo = new SortedDictionary<string, object>
            {
                { "identity", identity.DomainName },
                { "issued", IsoTime.WriteDate(today) },
                { "expiration", IsoTime.WriteDate(today.AddDays(365*5)) },
                { "authority", AUTHORITY_IDENTITY },
                { "URL", VERIFYURL },
                { "attestationFormat", ATTESTATIONTYPE_PERSONALINFO },
                { "usagePolicyUrl", USAGEPOLICY_URL },
                { "attestationId", attestationId.ToBase64() },
                { "data", dataToAttest }  // Insert dataToAttest here
            };

            // Create an Envelope for this document. Setting the info makes sure it's valid: it refuses a value
            // of a type the envelope does not allow
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeAttestation, "");
            envelope.SetAdditionalInfo(additionalInfo);

            // The document content is the data attested, as canonical JSON: we calculate the HASH based on it
            envelope.AddContent(CONTENT_NAME, CanonicalJson.Serialize(dataToAttest));

            // Create an identity and keys needed
            OdinId authorityIdentity = new OdinId(AUTHORITY_IDENTITY);

            var signedEnvelope = new SignedEnvelope() { Envelope = envelope };

            //  Now let's sign the envelope.
            signedEnvelope.CreateEnvelopeSignature(authorityIdentity, pwd, eccKey);

            return signedEnvelope;
        }

        // This function attests that the OdinId is associated with a human.
        public static SignedEnvelope AttestHuman(EccFullKeyData eccKey, SensitiveByteArray pwd, AsciiDomainName identity, byte[] attestationId)
        {
            var dataToAttest = new SortedDictionary<string, object>
            {
                { JsonKeyIsHuman, true }
            };

            return Attestation(eccKey, pwd, identity, dataToAttest, attestationId);
        }

        // This function attests to the legal name of the owner of the OdinId.
        public static SignedEnvelope AttestLegalName(EccFullKeyData eccKey, SensitiveByteArray pwd, AsciiDomainName identity, byte[] attestationId, string legalName)
        {
            var dataToAttest = new SortedDictionary<string, object>
            {
                { JsonKeyLegalName, legalName }
            };

            return Attestation(eccKey, pwd, identity, dataToAttest, attestationId);
        }

        /// <summary>
        /// A SubsetLegalName for personal names must include the full last name (surname) from the legal name 
        /// and at least one other element (first name, middle name(s)) either in full or as an initial, excluding
        /// trivial parts such as honorifics, prefixes, and suffixes.
        /// Example, given a fulle name of "Sir Winston Leonard Spencer Churchill":
        /// Valid: W. Churchill, Winston L. Churchill, W.L.S. Churchill, Leonard S. Churchill, Spencer Churchill, 
        /// Leonard Spencer Churchill, Winston Leonard Spencer Churchill
        /// </summary>
        /// <param name="eccKey"></param>
        /// <param name="pwd"></param>
        /// <param name="identity"></param>
        /// <param name="subsetLegalName"></param>
        /// <returns></returns>
        public static SignedEnvelope AttestSubsetLegalName(EccFullKeyData eccKey, SensitiveByteArray pwd, AsciiDomainName identity, byte[] attestationId, string subsetLegalName)
        {
            var dataToAttest = new SortedDictionary<string, object>
            {
                { JsonKeySubsetLegalName, subsetLegalName }
            };

            return Attestation(eccKey, pwd, identity, dataToAttest, attestationId);
        }

        // This function attests to the residential address of the owner of the OdinId.
        public static SignedEnvelope AttestResidentialAddress(EccFullKeyData eccKey, SensitiveByteArray pwd, AsciiDomainName identity, byte[] attestationId, SortedDictionary<string, object> address)
        {
            var dataToAttest = new SortedDictionary<string, object>
            {
                { JsonKeyResidentialAddress, address }
            };

            return Attestation(eccKey, pwd, identity, dataToAttest, attestationId);
        }

        // This function attests to the email address of the owner of the OdinId.
        public static SignedEnvelope AttestEmailAddress(EccFullKeyData eccKey, SensitiveByteArray pwd, AsciiDomainName identity, byte[] attestationId, string emailAddress)
        {
            var dataToAttest = new SortedDictionary<string, object>
            {
                { JsonKeyEmailAddress, emailAddress }
            };

            return Attestation(eccKey, pwd, identity, dataToAttest, attestationId);
        }

        // This function attests to the phone number of the owner of the OdinId.
        public static SignedEnvelope AttestPhoneNumber(EccFullKeyData eccKey, SensitiveByteArray pwd, AsciiDomainName identity, byte[] attestationId, string phoneNumber)
        {
            var dataToAttest = new SortedDictionary<string, object>
            {
                { JsonKeyPhoneNumber, phoneNumber }
            };

            return Attestation(eccKey, pwd, identity, dataToAttest, attestationId);
        }

        // This function attests to the birthdate of the owner of the OdinId.
        public static SignedEnvelope AttestBirthdate(EccFullKeyData eccKey, SensitiveByteArray pwd, AsciiDomainName identity, byte[] attestationId, DateOnly birthdate)
        {
            var dataToAttest = new SortedDictionary<string, object>
            {
                { JsonKeyBirthdate, IsoTime.WriteDate(birthdate) }
            };

            return Attestation(eccKey, pwd, identity, dataToAttest, attestationId);
        }

        // This function attests to the nationality of the owner of the OdinId.
        public static SignedEnvelope AttestNationality(EccFullKeyData eccKey, SensitiveByteArray pwd, AsciiDomainName identity, byte[] attestationId, string nationality)
        {
            var dataToAttest = new SortedDictionary<string, object>
            {
                { JsonKeyNationality, nationality }
            };

            return Attestation(eccKey, pwd, identity, dataToAttest, attestationId);
        }
    }
}
