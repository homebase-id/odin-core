using Odin.Core.Cryptography.Data;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Core.Time;
using Odin.Core.Util;
using System;
using System.Collections.Generic;

namespace Odin.Signatures
{
    public class InstructionSignedEnvelope
    {
        public const string ENVELOPE_SUB_TYPE_ATTESTATION = "attestation";
        public const string ENVELOPE_SUB_TYPE_KEY_REGISTRATION = "key registration";

        /// <summary>
        /// The name of an instruction's one content: the canonical JSON (RFC 8785) of the envelope's AdditionalInfo.
        /// </summary>
        public const string CONTENT_NAME = "AdditionalInfo";

        public static SignedEnvelope VerifyInstructionEnvelope(string instructionSignedEnvelope)
        {
            if (instructionSignedEnvelope.Length < 10)
                throw new ArgumentException("Too small, expecting an ODIN signed envelope JSON");

            SignedEnvelope signedEnvelope;

            try
            {
                signedEnvelope = SignedEnvelope.Deserialize(instructionSignedEnvelope);
            }
            catch (Exception ex)
            {
                throw new ArgumentException($"Unable to parse JSON {ex.Message}");
            }

            // Verify the embedded signature. This says the envelope is intact, not whose key signed it:
            // the caller compares the key with the identity's own.
            var intact = signedEnvelope.CheckIntact();
            if (intact.Intact == false)
                throw new ArgumentException($"Unable to verify signatures. {intact.Problem}");

            AsciiDomainName id;
            try
            {
                id = new AsciiDomainName(signedEnvelope.Signatures[0].Identity);
            }
            catch (Exception ex)
            {
                throw new ArgumentException($"Invalid identity {ex.Message}");
            }

            if (signedEnvelope.Envelope.EnvelopeType != EnvelopeData.EnvelopeTypeInstruction)
                throw new ArgumentException($"ContentType must be 'request'");

            if (signedEnvelope.Signatures[0].TimeStamp < UnixTimeUtc.Now().AddMinutes(-20) || signedEnvelope.Signatures[0].TimeStamp > UnixTimeUtc.Now().AddMinutes(+20))
                throw new ArgumentException($"Your clock is too much out of sync or request too old");


            return signedEnvelope;
        }

        private static SignedEnvelope CreateInstructionEnvelope(EccFullKeyData eccKey, SensitiveByteArray pwd, AsciiDomainName identity, string envelopeSubType, SortedDictionary<string, object> instructionData)
        {
            // There's something to sort out here
            string USAGEPOLICY_URL = $"https://{identity.DomainName}/policies/request-usage-policy";

            // Let's say we have a document (possibly a file)
            // We want some additional information in the envelope
            var additionalInfo = new SortedDictionary<string, object>
            {
                // { "identity", identity.DomainName },
                { "requestTimestampSeconds", UnixTimeUtc.Now().seconds },
                { "expirationTimestampSeconds", UnixTimeUtc.Now().AddSeconds(3600*24*14).seconds },
                { "usagePolicyUrl", USAGEPOLICY_URL }
            };

            // Insert data relevant for the request here. A member that has no value is left out
            if (instructionData != null)
                additionalInfo["data"] = instructionData;

            // Make sure it's valid
            if (EnvelopeData.VerifyAdditionalInfoTypes(additionalInfo) == false)
                throw new Exception("Invalid additional data");

            // The document content is the whole of additionalInfo, as canonical JSON
            byte[] content = CanonicalJson.Serialize(additionalInfo);

            // Create an Envelope for this document
            var envelope = new EnvelopeData(EnvelopeData.EnvelopeTypeInstruction, envelopeSubType);
            envelope.SetAdditionalInfo(additionalInfo);
            envelope.AddContent(CONTENT_NAME, content);

            var signedEnvelope = new SignedEnvelope() { Envelope = envelope };

            //  Now let's sign the envelope.
            signedEnvelope.CreateEnvelopeSignature(new OdinId(identity), pwd, eccKey);


            // For michael to look at the JSON
            // string s = signedEnvelope.GetCompactSortedJson();

            return signedEnvelope;
        }

        // Create an instruction to attest the supplied data
        public static SignedEnvelope CreateInstructionAttestation(EccFullKeyData eccKey, SensitiveByteArray pwd, AsciiDomainName identity, SortedDictionary<string, object> dataToAtttest)
        {
            return CreateInstructionEnvelope(eccKey, pwd, identity, ENVELOPE_SUB_TYPE_ATTESTATION, dataToAtttest);
        }

        // Create an instruction to attest the supplied data
        public static SignedEnvelope CreateInstructionKeyRegistration(EccFullKeyData eccKey, SensitiveByteArray pwd, AsciiDomainName identity, SortedDictionary<string, object> data)
        {
            return CreateInstructionEnvelope(eccKey, pwd, identity, ENVELOPE_SUB_TYPE_KEY_REGISTRATION, data);
        }
    }
}
