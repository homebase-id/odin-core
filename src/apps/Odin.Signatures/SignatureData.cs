using Odin.Core.Cryptography.Crypto;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Core.Time;
using System;
using System.Collections.Generic;
using Odin.Core.Cryptography.Data;

namespace Odin.Signatures
{
    /// <summary>
    /// One identity's signature. DataHash is the SHA-256 of what the signature covers; the signature itself is
    /// made over the canonical JSON (RFC 8785) of this object without its Signature member, so it covers the
    /// identity, the key, the time, the algorithms and the role as well. See SPEC.md.
    /// </summary>
    public class SignatureData
    {
        public const int CurrentVersion = 2;
        public const int DataHashLength = 32;

        /// <summary>The edition of the signature's own shape. A reader refuses one it does not know.</summary>
        public int Version { get; set; } = CurrentVersion;

        public byte[] DataHash { get; set; }

        public string DataHashAlgorithm { get; set; }

        public OdinId Identity { get; set; }

        public string PublicKeyJwkBase64Url { get; set; }

        /// <summary>When the signer says it signed.</summary>
        public UnixTimeUtc TimeStamp { get; set; }

        public string SignatureAlgorithm { get; set; }

        /// <summary>In what capacity the identity signs: seller, buyer, witness. Optional.</summary>
        public string Role { get; set; }

        /// <summary>The raw signature: for ES384 the two numbers one after the other, 96 bytes. Not DER.</summary>
        public byte[] Signature { get; set; }

        public SignatureData()
        {
            // Default constructor
        }

        /// <summary>
        /// Step one of two: everything of a signature but the signature itself. Sign
        /// <see cref="GetBytesToSign"/> with the key, wherever the key lives, and hand the result to
        /// <see cref="SetSignature"/>.
        /// </summary>
        /// <param name="data">What the signature covers</param>
        /// <param name="identity">Who signs</param>
        /// <param name="publicKeyJwkBase64Url">The signer's public key on P-384, as a base64url JWK</param>
        /// <param name="role">Optional: in what capacity the identity signs</param>
        public static SignatureData Prepare(byte[] data, OdinId identity, string publicKeyJwkBase64Url, string role = null)
        {
            if (data == null || data.Length == 0)
                throw new ArgumentNullException(nameof(data));

            var s = new SignatureData
            {
                DataHash = ByteArrayUtil.CalculateSHA256Hash(data),
                DataHashAlgorithm = HashUtil.SHA256Algorithm,
                Identity = identity,
                PublicKeyJwkBase64Url = publicKeyJwkBase64Url,
                TimeStamp = UnixTimeUtc.Now(),
                SignatureAlgorithm = Es384.Name,
                Role = role
            };

            var problem = s.FindProblem(signed: false);
            if (problem != null)
                throw new SignedEnvelopeException(problem);

            return s;
        }

        /// <summary>
        /// The bytes the signature is made over: the canonical JSON of this object without its Signature member.
        /// </summary>
        public byte[] GetBytesToSign()
        {
            var problem = FindProblem(signed: false);
            if (problem != null)
                throw new SignedEnvelopeException(problem);

            return CanonicalJson.Serialize(ToCanonicalObject(withSignature: false));
        }

        /// <summary>
        /// Step two of two: takes the raw signature of <see cref="GetBytesToSign"/> (see
        /// <see cref="Es384.DerToRaw"/> for one in DER form). Refused when it is not this key's signature.
        /// </summary>
        public void SetSignature(byte[] rawSignature)
        {
            if (rawSignature == null)
                throw new ArgumentNullException(nameof(rawSignature));

            if (!Es384.Verify(PublicKeyJwkBase64Url, GetBytesToSign(), rawSignature))
                throw new SignedEnvelopeException($"Not the signature of {Identity.DomainName}'s key over the bytes to sign");

            Signature = rawSignature;
        }

        /// <summary>
        /// Signs a generic set of data and creates a signature
        /// </summary>
        /// <param name="data"></param>
        /// <param name="identity"></param>
        /// <param name="keyPwd"></param>
        /// <param name="eccKey">A key on P-384</param>
        /// <param name="role">Optional: in what capacity the identity signs</param>
        /// <returns></returns>
        /// <exception cref="ArgumentNullException"></exception>
        public static SignatureData NewSignature(byte[] data, OdinId identity, SensitiveByteArray keyPwd, EccFullKeyData eccKey, string role = null)
        {
            if (keyPwd == null)
                throw new ArgumentNullException(nameof(keyPwd));
            if (eccKey == null)
                throw new ArgumentNullException(nameof(eccKey));

            var s = Prepare(data, identity, eccKey.PublicKeyJwkBase64Url(), role);
            s.SetSignature(Es384.Sign(keyPwd, eccKey, s.GetBytesToSign()));
            return s;
        }

        /// <summary>
        /// Whether the signature covers exactly this data and verifies with the key it carries. Says nothing
        /// about whose key that is.
        /// </summary>
        public static bool Verify(SignatureData signatureData, byte[] dataOriginallySigned)
        {
            if (signatureData == null)
                throw new ArgumentNullException(nameof(signatureData));
            if (dataOriginallySigned == null)
                throw new ArgumentNullException(nameof(dataOriginallySigned));

            return signatureData.Covers(ByteArrayUtil.CalculateSHA256Hash(dataOriginallySigned)) && signatureData.VerifySignature();
        }

        /// <summary>Whether DataHash is this hash.</summary>
        internal bool Covers(byte[] dataHash)
        {
            return DataHash != null && ByteArrayUtil.EquiByteArrayCompare(dataHash, DataHash);
        }

        /// <summary>
        /// Whether the version and the algorithms are known and the signature is the carried key's signature
        /// of this object's other members.
        /// </summary>
        public bool VerifySignature()
        {
            return FindProblem() == null &&
                   Es384.Verify(PublicKeyJwkBase64Url, CanonicalJson.Serialize(ToCanonicalObject(withSignature: false)), Signature);
        }

        /// <summary>
        /// What keeps this from being a signature the format allows, or null when it is fine: the version, the
        /// algorithms, the members that have to be there. Whether the signature verifies is
        /// <see cref="VerifySignature"/>.
        /// </summary>
        public string FindProblem(bool signed = true)
        {
            var who = Identity.HasValue() ? $"The signature of {Identity.DomainName}" : "A signature";

            if (Version != CurrentVersion)
                return $"{who} has the version {Version}; the one known is {CurrentVersion}";
            if (!Identity.HasValue())
                return $"{who} has no Identity";
            if (DataHashAlgorithm != HashUtil.SHA256Algorithm)
                return $"{who} has the DataHashAlgorithm {DataHashAlgorithm}; the one known is {HashUtil.SHA256Algorithm}";
            if (SignatureAlgorithm != Es384.Name)
                return $"{who} has the SignatureAlgorithm {SignatureAlgorithm}; the one known is {Es384.Name}";
            if (DataHash == null || DataHash.Length != DataHashLength)
                return $"{who} needs a DataHash of {DataHashLength} bytes";
            if (TimeStamp.milliseconds > CanonicalJson.MaxNumber || TimeStamp.milliseconds < -CanonicalJson.MaxNumber)
                return $"{who} has a TimeStamp that is not a time";
            if (!Es384.IsPublicKey(PublicKeyJwkBase64Url))
                return $"{who} needs a public key on {Es384.Curve} as a base64url JWK, the curve of {Es384.Name}";
            if (signed && (Signature == null || Signature.Length != Es384.SignatureLength))
                return $"{who} needs a raw Signature of {Es384.SignatureLength} bytes";

            // What is left is text: the role
            return CanonicalJson.FindProblem(ToCanonicalObject(withSignature: false));
        }

        internal SortedDictionary<string, object> ToCanonicalObject(bool withSignature)
        {
            var o = new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                { nameof(Version), (long)Version },
                { nameof(DataHash), Convert.ToBase64String(DataHash) },
                { nameof(DataHashAlgorithm), DataHashAlgorithm },
                { nameof(Identity), Identity.DomainName },
                { nameof(PublicKeyJwkBase64Url), PublicKeyJwkBase64Url },
                { nameof(TimeStamp), TimeStamp.milliseconds },
                { nameof(SignatureAlgorithm), SignatureAlgorithm }
            };

            // A member that has no value is left out
            if (Role != null)
                o[nameof(Role)] = Role;
            if (withSignature)
                o[nameof(Signature)] = Convert.ToBase64String(Signature);

            return o;
        }

        internal static SignatureData FromCanonicalObject(object value, string where)
        {
            var members = new Members(value, where,
                nameof(Version), nameof(DataHash), nameof(DataHashAlgorithm), nameof(Identity), nameof(PublicKeyJwkBase64Url),
                nameof(TimeStamp), nameof(SignatureAlgorithm), nameof(Role), nameof(Signature));

            if (!members.Has(nameof(Version)))
                throw new SignedEnvelopeException($"{where} has no Version: it is the prototype's format, which is no longer read");
            var version = members.Number(nameof(Version));
            if (version != CurrentVersion)
                throw new SignedEnvelopeException($"{where} has the version {version}; the one known is {CurrentVersion}");

            var signature = new SignatureData
            {
                Version = CurrentVersion,
                DataHash = members.Base64(nameof(DataHash)),
                DataHashAlgorithm = members.Text(nameof(DataHashAlgorithm)),
                Identity = members.Identity(nameof(Identity)),
                PublicKeyJwkBase64Url = members.Text(nameof(PublicKeyJwkBase64Url)),
                TimeStamp = new UnixTimeUtc(members.Number(nameof(TimeStamp))),
                SignatureAlgorithm = members.Text(nameof(SignatureAlgorithm)),
                Role = members.OptionalText(nameof(Role)),
                Signature = members.Base64(nameof(Signature))
            };

            var problem = signature.FindProblem();
            if (problem != null)
                throw new SignedEnvelopeException($"{where}: {problem}");

            return signature;
        }
    }
}
