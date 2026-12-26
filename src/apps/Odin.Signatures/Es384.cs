using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text;
using Odin.Core;
using Odin.Core.Cryptography.Data;

namespace Odin.Signatures
{
    /// <summary>
    /// ES384, the one signature algorithm of version 1: ECDSA on the curve P-384 with SHA-384. The signature
    /// is the two numbers r and s one after the other, 48 bytes each (what a browser's WebCrypto makes), not
    /// DER. The key travels as a JWK, base64url encoded.
    /// </summary>
    // Why keys are read and signatures verified here, beside EccPublicKeyData: that type reads a JWK only when
    // every member of it is text, so the "ext" (true) and "key_ops" (a list) a browser adds make it throw, and
    // it verifies a signature in DER form. The format carries raw signatures and takes a JWK as a browser
    // exports it. The core project is left as it is, so the reading and verifying the format needs are here.
    public static class Es384
    {
        public const string Name = "ES384";
        public const string Curve = "P-384";
        public const int CoordinateLength = 48;
        public const int SignatureLength = 2 * CoordinateLength;

        /// <summary>
        /// Whether the text is a base64url JWK of a public key on P-384. Members other than kty, crv, x and y
        /// are ignored: a browser adds "ext" and "key_ops" when it exports a key. All but "d": a JWK with a
        /// "d" member holds the private key, and is not a public key.
        /// </summary>
        public static bool IsPublicKey(string publicKeyJwkBase64Url)
        {
            return TryImport(publicKeyJwkBase64Url, _ => true);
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

        /// <summary>
        /// The same key as a base64url JWK with its four members only, kty, crv, x and y: the form
        /// <see cref="EccPublicKeyData.PublicKeyJwkBase64Url"/> writes and
        /// <see cref="EccPublicKeyData.FromJwkBase64UrlPublicKey"/> reads back. For handing a key a signature
        /// carries, which may be written as a browser exports it, to code that works with that type.
        /// </summary>
        /// <exception cref="SignedEnvelopeException">Not a public key on P-384</exception>
        public static string PlainPublicKeyJwkBase64Url(string publicKeyJwkBase64Url)
        {
            if (!IsPublicKey(publicKeyJwkBase64Url) || !TryReadPublicKey(publicKeyJwkBase64Url, out var point))
                throw new SignedEnvelopeException($"Not a public key on {Curve} as a base64url JWK");

            return Base64UrlEncoder.Encode(
                $"{{\"kty\":\"EC\",\"crv\":\"{Curve}\",\"x\":\"{Base64UrlEncoder.Encode(point.X)}\",\"y\":\"{Base64UrlEncoder.Encode(point.Y)}\"}}");
        }

        /// <summary>Whether the raw signature (96 bytes) is the key's signature of the data.</summary>
        public static bool Verify(string publicKeyJwkBase64Url, byte[] data, byte[] rawSignature)
        {
            if (data == null || rawSignature == null || rawSignature.Length != SignatureLength)
                return false;

            return TryImport(publicKeyJwkBase64Url, ecdsa =>
                ecdsa.VerifyData(data, rawSignature, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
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

        // Reads the key, imports it and hands it to "use" for its answer. False when the text is not a public key on P-384
        private static bool TryImport(string publicKeyJwkBase64Url, Func<ECDsa, bool> use)
        {
            if (!TryReadPublicKey(publicKeyJwkBase64Url, out var point))
                return false;

            try
            {
                // refuses a point that is not on the curve
                using var ecdsa = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP384, Q = point });
                return use(ecdsa);
            }
            // Linux and macOS refuse such a point with CryptographicException; Windows with
            // PlatformNotSupportedException ("the curve or its parameters are not valid for this platform")
            catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
            {
                return false;
            }
        }

        private static bool TryReadPublicKey(string publicKeyJwkBase64Url, out ECPoint point)
        {
            point = default;
            if (!TryDecodeBase64Url(publicKeyJwkBase64Url, out var jwkUtf8))
                return false;

            try
            {
                // The JWK is read by the format's own reader, so every reader agrees on what a key is: UTF-8,
                // text that is Unicode, no member twice, the values the format allows. Members beside the four
                // are read and not used
                var text = StrictUtf8.GetString(jwkUtf8);
                if (CanonicalJson.Parse(text) is not SortedDictionary<string, object> jwk ||
                    Text(jwk, "kty") != "EC" || Text(jwk, "crv") != Curve)
                    return false;

                // All but one: "d" is the private key (RFC 7518 section 6.2.2), and a JWK that has it is what
                // exporting the private key gives. The key text is kept as it is and written into every copy
                // of the envelope, so such a JWK is not taken as a public key, whatever its d holds
                if (jwk.ContainsKey("d"))
                    return false;

                if (!TryDecodeBase64Url(Text(jwk, "x"), out var x) || !TryDecodeBase64Url(Text(jwk, "y"), out var y) ||
                    x.Length != CoordinateLength || y.Length != CoordinateLength)
                    return false;

                point = new ECPoint { X = x, Y = y };
                return true;
            }
            catch (Exception e) when (e is SignedEnvelopeException or ArgumentException)
            {
                return false; // not UTF-8, or not JSON the format reads
            }
        }

        // Base64url without padding (RFC 4648 section 5), in the one spelling of the bytes. The key text is part
        // of what is signed and another implementation takes it as it stands, so what the decoder would also
        // take is refused: padding, the standard alphabet, whitespace, bits set beyond the last byte
        private static bool TryDecodeBase64Url(string text, out byte[] bytes)
        {
            bytes = null;
            if (string.IsNullOrEmpty(text))
                return false;

            try
            {
                var decoded = Base64UrlEncoder.Decode(text);
                if (Base64UrlEncoder.Encode(decoded) != text)
                    return false;

                bytes = decoded;
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        private static string Text(SortedDictionary<string, object> jwk, string member)
        {
            return jwk.TryGetValue(member, out var value) ? value as string : null;
        }
    }
}
