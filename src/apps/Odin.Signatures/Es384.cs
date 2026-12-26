using System;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text.Json;
using Odin.Core;
using Odin.Core.Cryptography.Data;

namespace Odin.Signatures
{
    /// <summary>
    /// ES384, the one signature algorithm of version 2: ECDSA on the curve P-384 with SHA-384. The signature
    /// is the two numbers r and s one after the other, 48 bytes each (what a browser's WebCrypto makes), not
    /// DER. The key travels as a JWK, base64url encoded.
    /// </summary>
    public static class Es384
    {
        public const string Name = "ES384";
        public const string Curve = "P-384";
        public const int CoordinateLength = 48;
        public const int SignatureLength = 2 * CoordinateLength;

        /// <summary>
        /// Whether the text is a base64url JWK of a public key on P-384. Members other than kty, crv, x and y
        /// are ignored: a browser adds "ext" and "key_ops" when it exports a key.
        /// </summary>
        public static bool IsPublicKey(string publicKeyJwkBase64Url)
        {
            if (!TryReadPublicKey(publicKeyJwkBase64Url, out var point))
                return false;

            try
            {
                using var _ = Import(point); // refuses a point that is not on the curve
                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        /// <summary>
        /// Whether two JWKs are the same public key on P-384, however each is written (member order,
        /// whitespace, extra members).
        /// </summary>
        public static bool IsSameKey(string publicKeyJwkBase64UrlA, string publicKeyJwkBase64UrlB)
        {
            return TryReadPublicKey(publicKeyJwkBase64UrlA, out var a) &&
                   TryReadPublicKey(publicKeyJwkBase64UrlB, out var b) &&
                   ByteArrayUtil.EquiByteArrayCompare(a.X, b.X) &&
                   ByteArrayUtil.EquiByteArrayCompare(a.Y, b.Y);
        }

        /// <summary>Whether the raw signature (96 bytes) is the key's signature of the data.</summary>
        public static bool Verify(string publicKeyJwkBase64Url, byte[] data, byte[] rawSignature)
        {
            if (data == null || rawSignature == null || rawSignature.Length != SignatureLength)
                return false;

            if (!TryReadPublicKey(publicKeyJwkBase64Url, out var point))
                return false;

            try
            {
                using var ecdsa = Import(point);
                return ecdsa.VerifyData(data, rawSignature, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        /// <summary>Signs the data with a P-384 key and returns the raw signature (96 bytes).</summary>
        /// <exception cref="SignedEnvelopeException">The key is not on P-384</exception>
        public static byte[] Sign(SensitiveByteArray keyPwd, EccFullKeyData eccKey, byte[] data)
        {
            if (keyPwd == null)
                throw new ArgumentNullException(nameof(keyPwd));
            if (eccKey == null)
                throw new ArgumentNullException(nameof(eccKey));
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            if (!IsPublicKey(eccKey.PublicKeyJwkBase64Url()))
                throw new SignedEnvelopeException($"{Name} signs with a key on {Curve}; this key is on another curve");

            return DerToRaw(eccKey.Sign(keyPwd, data));
        }

        /// <summary>
        /// Turns an ECDSA signature in DER form (a sequence of the two numbers, what
        /// <see cref="EccFullKeyData.Sign"/> and most server libraries make) into the raw form.
        /// </summary>
        /// <exception cref="SignedEnvelopeException">Not a DER signature that fits P-384</exception>
        public static byte[] DerToRaw(byte[] derSignature)
        {
            if (derSignature == null)
                throw new ArgumentNullException(nameof(derSignature));

            try
            {
                var reader = new AsnReader(derSignature, AsnEncodingRules.DER);
                var sequence = reader.ReadSequence();
                reader.ThrowIfNotEmpty();

                var raw = new byte[SignatureLength];
                CopyNumber(sequence.ReadIntegerBytes().Span, raw.AsSpan(0, CoordinateLength));
                CopyNumber(sequence.ReadIntegerBytes().Span, raw.AsSpan(CoordinateLength, CoordinateLength));
                sequence.ThrowIfNotEmpty();
                return raw;
            }
            catch (AsnContentException e)
            {
                throw new SignedEnvelopeException($"Not a DER signature: {e.Message}");
            }
        }

        // A DER number carries a leading zero byte when its top bit is set, and drops leading zero bytes otherwise
        private static void CopyNumber(ReadOnlySpan<byte> number, Span<byte> target)
        {
            number = number.TrimStart((byte)0);
            if (number.Length > target.Length)
                throw new SignedEnvelopeException($"Not a signature on {Curve}: a number is longer than {target.Length} bytes");

            number.CopyTo(target.Slice(target.Length - number.Length));
        }

        private static ECDsa Import(ECPoint point)
        {
            return ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP384, Q = point });
        }

        private static bool TryReadPublicKey(string publicKeyJwkBase64Url, out ECPoint point)
        {
            point = default;
            if (string.IsNullOrEmpty(publicKeyJwkBase64Url))
                return false;

            try
            {
                using var jwk = JsonDocument.Parse(Base64UrlEncoder.DecodeString(publicKeyJwkBase64Url));
                var root = jwk.RootElement;
                if (root.ValueKind != JsonValueKind.Object || Text(root, "kty") != "EC" || Text(root, "crv") != Curve)
                    return false;

                var x = Base64UrlEncoder.Decode(Text(root, "x") ?? "");
                var y = Base64UrlEncoder.Decode(Text(root, "y") ?? "");
                if (x.Length != CoordinateLength || y.Length != CoordinateLength)
                    return false;

                point = new ECPoint { X = x, Y = y };
                return true;
            }
            catch (Exception e) when (e is FormatException or JsonException or ArgumentException)
            {
                return false; // not base64url, not UTF-8, not JSON
            }
        }

        private static string Text(JsonElement jwk, string member)
        {
            return jwk.TryGetProperty(member, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
    }
}
