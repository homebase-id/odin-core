namespace Odin.Hosting.UnifiedV2.PublicKeys;

/// <summary>
/// The identity's signing public key as <c>GET /api/v2/public/keys/signing</c> answers it: the key and its checksum as
/// the V1 guest route answers them (<see cref="Odin.Services.EncryptionKeyService.GetPublicKeyResponse"/>), and the
/// same key as a JWK.  The signing key has no expiry, so the answer carries none.
/// </summary>
public class V2SigningPublicKeyResponse
{
    /// <summary>
    /// The key as DER (SubjectPublicKeyInfo).  It spells the curve out by its parameters, not by its name, which a
    /// browser's <c>importKey("spki", ...)</c> may refuse: a browser imports <see cref="PublicKeyJwk"/>.
    /// </summary>
    public byte[] PublicKey { get; set; }

    /// <summary>The CRC32C of <see cref="PublicKey"/>.</summary>
    public uint Crc32 { get; set; }

    /// <summary>
    /// The same key as a JWK, a string: its four members <c>kty</c>, <c>crv</c>, <c>x</c> and <c>y</c>, which a
    /// browser, Kotlin and Rust all import.
    /// </summary>
    public string PublicKeyJwk { get; set; }
}
