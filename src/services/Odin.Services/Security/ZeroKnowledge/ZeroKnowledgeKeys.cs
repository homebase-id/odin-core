using System;
using System.Text.Json;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Cryptography.Login;
using Odin.Core.Exceptions;
using Odin.Core.Time;
using Odin.Services.EncryptionKeyService;
using Odin.Services.Util;

namespace Odin.Services.Security.ZeroKnowledge;

/// <summary>
/// The owner's zero-knowledge keys, as stored (docs/zero-knowledge-keys-plan.md and
/// docs/zero-knowledge-recovery-plan.md).  Every value is made and opened in the browser; the
/// server only stores them.
/// </summary>
/// <remarks>
/// One record, so a reset with today's master key, which forgets it, forgets every copy tied to the
/// lost zero-knowledge master key with it.  One value locked by that key lives outside it, in
/// <see cref="ZkSigningKeyRecord"/>; <c>ZeroKnowledgeKeyService.DeleteAsync</c> removes both.  A value
/// added as a record of its own has to be added there too.
/// </remarks>
public sealed record ZkKeyRecord
{
    /// <summary>The salt for the second password key: pbkdf2(password, salt), as today's KEK.</summary>
    public string ZkSaltKek64 { get; init; }

    /// <summary>The zero-knowledge master key, locked by the second password key.</summary>
    public string ZkKekEncryptedZkMasterKey { get; init; }

    /// <summary>The zero-knowledge master key, locked by the recovery phrase.  Null until the takeover.</summary>
    public string PhraseKeyEncryptedZkMasterKey { get; init; }

    /// <summary>The recovery phrase, locked by the zero-knowledge master key, for showing it again.</summary>
    public string ZkMasterKeyEncryptedPhraseKey { get; init; }

    /// <summary>
    /// The public half of the phrase's key pair (P-384, a JWK), made by the browser at the takeover.
    /// The browser seals the password to it at a password login, which needs no phrase; only the
    /// phrase opens what is sealed.
    /// </summary>
    public string PhrasePublicKeyJwk { get; init; }

    /// <summary>The private half of the phrase's key pair (PKCS8), locked by the recovery phrase.</summary>
    public string PhraseKeyEncryptedPhrasePrivateKey { get; init; }

    /// <summary>
    /// The owner's password, sealed to <see cref="PhrasePublicKeyJwk"/>: what recovery with the phrase
    /// gives back.  Sealed, not locked by the zero-knowledge master key, so someone who once had the
    /// password can't read the next one.  Null until a password login or change writes it.
    /// </summary>
    public string PhrasePublicKeyEncryptedPassword { get; init; }

    /// <summary>
    /// Today's master key, locked by the reset key (derived one way from the recovery phrase), so
    /// recovery with the phrase can always reset the password, even when someone with the password
    /// sealed junk as the password copy.  The server locks it itself, so it is correct by
    /// construction.
    /// </summary>
    public SymmetricKeyEncryptedAes ResetKeyEncryptedMasterKey { get; init; }

    /// <summary>
    /// The friends' public key (P-384, a JWK), made by the browser at each deal it makes: the phrase
    /// key pair's twin (docs/owner-keys.md, <c>Smr-PK-Pub</c>).
    /// </summary>
    public string ShamirPublicKeyJwk { get; init; }

    /// <summary>The friends' private key (PKCS8), locked by the secret the friends' shards rebuild.</summary>
    public string ShamirKeyEncryptedShamirPrivateKey { get; init; }

    /// <summary>The zero-knowledge master key, locked by the secret the friends' shards rebuild.</summary>
    public string ShamirKeyEncryptedZkMasterKey { get; init; }

    /// <summary>
    /// The password sealed to <see cref="ShamirPublicKeyJwk"/>: what recovery with friends gives back.
    /// Null after a deal until a password login writes it: the browser deals without the password.
    /// </summary>
    public string ShamirPublicKeyEncryptedPassword { get; init; }

    /// <summary>
    /// Today's master key, locked by the friends' reset key (derived one way from the secret the
    /// shards rebuild), as <see cref="ResetKeyEncryptedMasterKey"/> is by the phrase's.
    /// </summary>
    public SymmetricKeyEncryptedAes ShamirResetKeyEncryptedMasterKey { get; init; }

    public UnixTimeUtc Created { get; init; }

    public UnixTimeUtc Updated { get; init; }

    /// <summary>
    /// Whether a friend deal's copies are here.  Without them a friend deal can recover nothing: it was
    /// dealt by the server, before recovery in the browser, or a reset with today's master key forgot
    /// them.
    /// </summary>
    public bool HasShamirCopies() => ShamirPublicKeyJwk != null && ShamirKeyEncryptedShamirPrivateKey != null &&
                                     ShamirKeyEncryptedZkMasterKey != null && ShamirResetKeyEncryptedMasterKey != null;

    /// <summary>
    /// Whether the phrase copies are here.  Once the phrase is taken over, their absence means a reset
    /// with today's master key forgot them, and the owner types the phrase in again.
    /// </summary>
    public bool HasPhraseCopies() => PhraseKeyEncryptedZkMasterKey != null && ZkMasterKeyEncryptedPhraseKey != null &&
                                     PhrasePublicKeyJwk != null && PhraseKeyEncryptedPhrasePrivateKey != null &&
                                     ResetKeyEncryptedMasterKey != null;
}

/// <summary>
/// The identity's signing key pair, as stored (docs/owner-keys.md, "The signing key"): made by the browser, written
/// once, on an identity that has none, and never changed.
/// </summary>
/// <remarks>
/// A record of its own beside <see cref="ZkKeyRecord"/>, not a part of it: that record's writers (a password login,
/// the phrase, a friend deal) each write the whole of it back, and would put it back without a signing key stored
/// since they read it.  A reset with today's master key forgets both records together.
/// </remarks>
public sealed record ZkSigningKeyRecord
{
    /// <summary>
    /// The public half (P-384, a JWK of its four members <c>kty</c>, <c>crv</c>, <c>x</c> and <c>y</c>): the key the
    /// identity publishes (docs/owner-keys.md, <c>Sign-PK-Pub</c>).
    /// </summary>
    public string SigningPublicKeyJwk { get; init; }

    /// <summary>
    /// The private half (PKCS8), locked by the zero-knowledge master key.  Stored as given: nothing on the server opens
    /// it or signs with it.
    /// </summary>
    public string ZkMasterKeyEncryptedSigningPrivateKey { get; init; }

    public UnixTimeUtc Created { get; init; }
}

/// <summary>
/// The browser's keys, sent when it first makes them and on every password change: a password change
/// re-locks the master key.
/// </summary>
public sealed class ZkKeysRequest
{
    public string ZkSaltKek64 { get; set; }
    public string ZkKekEncryptedZkMasterKey { get; set; }

    /// <summary>
    /// The new password sealed to the phrase's public key, once the phrase was taken over.  Without
    /// it a password change forgets the copy, and the next password login writes it.
    /// </summary>
    public string PhrasePublicKeyEncryptedPassword { get; set; }

    /// <summary>The new password sealed to the friends' public key, once there is a friend deal.</summary>
    public string ShamirPublicKeyEncryptedPassword { get; set; }

    public void Validate()
    {
        ZkBlob.AssertBase64(ZkSaltKek64, nameof(ZkSaltKek64), exactLength: 16);
        ZkBlob.AssertLocked(ZkKekEncryptedZkMasterKey, nameof(ZkKekEncryptedZkMasterKey));
        ZkBlob.AssertSealedOrNull(PhrasePublicKeyEncryptedPassword, nameof(PhrasePublicKeyEncryptedPassword));
        ZkBlob.AssertSealedOrNull(ShamirPublicKeyEncryptedPassword, nameof(ShamirPublicKeyEncryptedPassword));
    }
}

/// <summary>
/// The identity's signing key pair, made by the browser: the public half, and the private half locked by the
/// zero-knowledge master key.  Stored only on an identity that has no signing key.
/// </summary>
public sealed class ZkSigningKeyRequest
{
    /// <summary>
    /// The public half, a JWK: its text members <c>kty</c> (<c>EC</c>), <c>crv</c> (<c>P-384</c>), <c>x</c> and
    /// <c>y</c>.  Any other member is ignored, whatever its type, so a browser's <c>exportKey("jwk")</c> is taken as it
    /// is, with its <c>ext</c> and <c>key_ops</c>.  One that carries the private part (<c>d</c>) is refused, so the
    /// server is never handed the key it must not hold.
    /// </summary>
    public string SigningPublicKeyJwk { get; set; }

    /// <summary>The private half (PKCS8), locked by the zero-knowledge master key.</summary>
    public string ZkMasterKeyEncryptedSigningPrivateKey { get; set; }

    public void Validate()
    {
        PlainSigningPublicKeyJwk();
        ZkBlob.AssertLocked(ZkMasterKeyEncryptedSigningPrivateKey, nameof(ZkMasterKeyEncryptedSigningPrivateKey),
            maxLength: MaxLockedPrivateKeyLength);
    }

    /// <summary>
    /// The most characters a locked private half may have, as stored for the identity and as an app's copy: one
    /// limit, so that whatever is stored can also be copied.  A locked P-384 PKCS8 is under 300.
    /// </summary>
    public const int MaxLockedPrivateKeyLength = 1024;

    /// <summary>The most characters a posted public JWK may have.  A P-384 one as a browser exports it is under 300.</summary>
    public const int MaxPublicKeyJwkLength = 1024;

    /// <summary>
    /// The public half as it is stored and published: the four members <c>kty</c>, <c>crv</c>, <c>x</c> and <c>y</c>,
    /// and nothing else that was posted with them.  Refuses a <see cref="SigningPublicKeyJwk"/> that is not a P-384
    /// public key, or carries <c>d</c>.
    /// </summary>
    /// <remarks>
    /// The four members are read here, not by <see cref="ZkBlob.AssertPublicKey"/>, whose reader takes a JWK of text
    /// members only; it then checks the plain form made from them.
    /// </remarks>
    internal string PlainSigningPublicKeyJwk()
    {
        OdinValidationUtils.AssertNotNullOrEmpty(SigningPublicKeyJwk, nameof(SigningPublicKeyJwk));
        if (SigningPublicKeyJwk.Length > MaxPublicKeyJwkLength)
        {
            throw new OdinClientException(
                $"{nameof(SigningPublicKeyJwk)} is longer than {MaxPublicKeyJwkLength} characters",
                OdinClientErrorCode.ArgumentError);
        }

        string fourMembers = null;
        try
        {
            using var jwk = JsonDocument.Parse(SigningPublicKeyJwk);
            var root = jwk.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("d", out _))
                {
                    throw new OdinClientException(
                        $"{nameof(SigningPublicKeyJwk)} carries the private key (d); send the public half only",
                        OdinClientErrorCode.ArgumentError);
                }

                if (TextMember(root, "kty") == "EC" && TextMember(root, "crv") == "P-384" &&
                    TextMember(root, "x") is { } x && TextMember(root, "y") is { } y)
                {
                    fourMembers = JsonSerializer.Serialize(new { kty = "EC", crv = "P-384", x, y });
                }
            }
        }
        catch (JsonException)
        {
            // not JSON: refused below, as any other value that is not the key
        }

        if (fourMembers == null)
        {
            throw new OdinClientException($"{nameof(SigningPublicKeyJwk)} is not a P-384 public key", OdinClientErrorCode.ArgumentError);
        }

        ZkBlob.AssertPublicKey(fourMembers, nameof(SigningPublicKeyJwk));
        return ZkSeal.PublicKeyJwk(ZkSeal.RawPublicKey(fourMembers));
    }

    /// <summary>The member <paramref name="name"/> of <paramref name="jwk"/> when it is text; null when it is missing or of another type.</summary>
    private static string TextMember(JsonElement jwk, string name) =>
        jwk.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.String ? member.GetString() : null;
}

/// <summary>
/// The password sealed to the phrase's public key, as a password login writes it when the copy is
/// missing, with proof of the password itself (against an authentication nonce, as a password change
/// proves it).
/// </summary>
public sealed class ZkPasswordRequest
{
    /// <summary>Sealed to the phrase's public key; null to leave that copy as it is.</summary>
    public string PhrasePublicKeyEncryptedPassword { get; set; }

    /// <summary>Sealed to the friends' public key; null to leave that copy as it is.</summary>
    public string ShamirPublicKeyEncryptedPassword { get; set; }

    public PasswordReply CurrentAuthenticationPasswordReply { get; set; }

    public void Validate()
    {
        if (PhrasePublicKeyEncryptedPassword == null && ShamirPublicKeyEncryptedPassword == null)
        {
            throw new OdinClientException("No password copy to save", OdinClientErrorCode.ArgumentError);
        }

        ZkBlob.AssertSealedOrNull(PhrasePublicKeyEncryptedPassword, nameof(PhrasePublicKeyEncryptedPassword));
        ZkBlob.AssertSealedOrNull(ShamirPublicKeyEncryptedPassword, nameof(ShamirPublicKeyEncryptedPassword));
        OdinValidationUtils.AssertNotNull(CurrentAuthenticationPasswordReply, nameof(CurrentAuthenticationPasswordReply));
    }
}

/// <summary>
/// What the browser makes at a friend deal besides the shards: the friends' key pair, the
/// zero-knowledge master key locked by the secret the shards rebuild, and the friends' reset key.
/// No password copy: the browser deals without the password, so the next password login seals it.
/// </summary>
public sealed class ZkShamirCopiesRequest
{
    public string ShamirPublicKeyJwk { get; set; }
    public string ShamirKeyEncryptedShamirPrivateKey { get; set; }
    public string ShamirKeyEncryptedZkMasterKey { get; set; }

    /// <summary>
    /// The friends' reset key: hkdf(secret), one way.  The server locks today's master key with it and
    /// keeps nothing else of it.
    /// </summary>
    public string ResetKey64 { get; set; }

    public void Validate()
    {
        ZkBlob.AssertPublicKey(ShamirPublicKeyJwk, nameof(ShamirPublicKeyJwk));
        ZkBlob.AssertLocked(ShamirKeyEncryptedShamirPrivateKey, nameof(ShamirKeyEncryptedShamirPrivateKey));
        ZkBlob.AssertLocked(ShamirKeyEncryptedZkMasterKey, nameof(ShamirKeyEncryptedZkMasterKey));
        ZkBlob.AssertBase64(ResetKey64, nameof(ResetKey64), exactLength: ZkBlob.KeyLength);
    }
}

/// <summary>
/// The friend deal's copies recovery with friends needs, in the bundle sealed to the recovering
/// browser.  All useless without the secret the shards rebuild.
/// </summary>
public sealed class ZkShamirRecoveryCopies
{
    public string ShamirPublicKeyJwk { get; init; }
    public string ShamirKeyEncryptedShamirPrivateKey { get; init; }
    public string ShamirKeyEncryptedZkMasterKey { get; init; }

    /// <summary>Null when no password login wrote it since the deal; the page then offers the reset.</summary>
    public string ShamirPublicKeyEncryptedPassword { get; init; }
}

/// <summary>Asks for the recovery phrase for the takeover, with proof of the password itself.</summary>
public sealed class ZkPhraseHandoverRequest
{
    public PasswordReply CurrentAuthenticationPasswordReply { get; set; }

    public void Validate() =>
        OdinValidationUtils.AssertNotNull(CurrentAuthenticationPasswordReply, nameof(CurrentAuthenticationPasswordReply));
}

/// <summary>
/// What the browser makes from the recovery phrase: the zero-knowledge master key locked by it, the
/// phrase locked by the zero-knowledge master key, the phrase's key pair, and the reset key.
/// </summary>
public class ZkPhraseCopiesRequest
{
    public string PhraseKeyEncryptedZkMasterKey { get; set; }
    public string ZkMasterKeyEncryptedPhraseKey { get; set; }

    /// <summary>A new key pair: see <see cref="ZkKeyRecord.PhrasePublicKeyJwk"/>.</summary>
    public string PhrasePublicKeyJwk { get; set; }

    public string PhraseKeyEncryptedPhrasePrivateKey { get; set; }

    /// <summary>
    /// The reset key: hkdf(recovery phrase), one way.  The server locks today's master key with it
    /// and keeps nothing else of it.
    /// </summary>
    public string ResetKey64 { get; set; }

    /// <summary>
    /// The phrase's check value (<see cref="RecoveryPhraseCheck"/>), so the server refuses copies made
    /// with any other phrase: one the browser got wrong at the takeover, or one mistyped later.
    /// </summary>
    public string PhraseCheck64 { get; set; }

    public virtual void Validate()
    {
        ZkBlob.AssertLocked(PhraseKeyEncryptedZkMasterKey, nameof(PhraseKeyEncryptedZkMasterKey));
        ZkBlob.AssertLocked(ZkMasterKeyEncryptedPhraseKey, nameof(ZkMasterKeyEncryptedPhraseKey));
        ZkBlob.AssertPublicKey(PhrasePublicKeyJwk, nameof(PhrasePublicKeyJwk));
        ZkBlob.AssertLocked(PhraseKeyEncryptedPhrasePrivateKey, nameof(PhraseKeyEncryptedPhrasePrivateKey));
        ZkBlob.AssertBase64(PhraseCheck64, nameof(PhraseCheck64), exactLength: RecoveryPhraseCheck.Length);
        ZkBlob.AssertBase64(ResetKey64, nameof(ResetKey64), exactLength: ZkBlob.KeyLength);
    }
}

/// <summary>
/// The takeover: the phrase copies and the password sealed to the new public key, with proof of the
/// password itself.
/// </summary>
public sealed class ZkPhraseTakeoverRequest : ZkPhraseCopiesRequest
{
    public string PhrasePublicKeyEncryptedPassword { get; set; }

    public PasswordReply CurrentAuthenticationPasswordReply { get; set; }

    public override void Validate()
    {
        base.Validate();
        ZkBlob.AssertSealed(PhrasePublicKeyEncryptedPassword, nameof(PhrasePublicKeyEncryptedPassword));
        OdinValidationUtils.AssertNotNull(CurrentAuthenticationPasswordReply, nameof(CurrentAuthenticationPasswordReply));
    }
}

/// <summary>
/// Recovery with the phrase or with friends when the password copy doesn't log in: the reset key, a
/// new password, and the recovered zero-knowledge master key locked by the new password.
/// </summary>
public sealed class ZkResetRequest
{
    /// <summary>
    /// The reset key's base64, encrypted to the host's offline key as <c>resetpasswdrk</c> sends the
    /// phrase: it outlives any password, so it never travels readable past TLS.
    /// </summary>
    public EccEncryptedPayload EncryptedResetKey { get; set; }

    /// <summary>The new password, as a password is set (against fresh salts).</summary>
    public PasswordReply PasswordReply { get; set; }

    public ZkKeysRequest ZkKeys { get; set; }

    public void Validate()
    {
        OdinValidationUtils.AssertNotNull(EncryptedResetKey, nameof(EncryptedResetKey));
        if (EncryptedResetKey.KeyType != PublicPrivateKeyType.OfflineKey ||
            !(EncryptedResetKey.Iv?.Length > 0 && EncryptedResetKey.Salt?.Length > 0 && EncryptedResetKey.EncryptedData?.Length > 0))
        {
            throw new OdinClientException("EncryptedResetKey must be encrypted to the offline key", OdinClientErrorCode.ArgumentError);
        }

        ZkBlob.AssertPublicKey(EncryptedResetKey.RemotePublicKeyJwk, nameof(EncryptedResetKey.RemotePublicKeyJwk));
        OdinValidationUtils.AssertNotNull(PasswordReply, nameof(PasswordReply));
        OdinValidationUtils.AssertNotNull(ZkKeys, nameof(ZkKeys));
        ZkKeys.Validate();
    }
}

/// <summary>Where the owner's recovery phrase is (docs/zero-knowledge-recovery-plan.md, decision 3).</summary>
public enum RecoveryPhraseState
{
    /// <summary>No phrase was ever made.</summary>
    None = 0,

    /// <summary>The server still holds the phrase; the next password login takes it over.</summary>
    OnServer = 1,

    /// <summary>The browser holds it; the server can open none of its copies.</summary>
    TakenOver = 2,

    /// <summary>
    /// Taken over, but a reset with today's master key forgot its copies.  The owner types it in
    /// once to keep it.
    /// </summary>
    NeedsReentry = 3
}

/// <summary>What the browser needs after login to open its zero-knowledge master key.</summary>
public sealed class ZkStatusResponse
{
    /// <summary>Null when the browser has not made the keys yet.</summary>
    public string ZkSaltKek64 { get; init; }

    public string ZkKekEncryptedZkMasterKey { get; init; }

    public RecoveryPhraseState RecoveryPhrase { get; init; }

    /// <summary>
    /// The phrase's public key once the phrase is taken over (null before, and after a reset with
    /// today's master key until it is typed in again): a password login or change seals the password to it.
    /// </summary>
    public string PhrasePublicKeyJwk { get; init; }

    /// <summary>
    /// Whether the password copy exists.  The browser can't open it (only the phrase does), so it only
    /// writes one when it is missing.
    /// </summary>
    public bool HasPasswordCopy { get; init; }

    /// <summary>
    /// The friends' public key while there is a friend deal (null otherwise): a password login or
    /// change seals the password to it too.
    /// </summary>
    public string ShamirPublicKeyJwk { get; init; }

    /// <summary>Whether the friends' password copy exists; written, like the phrase's, only when missing.</summary>
    public bool HasShamirPasswordCopy { get; init; }

    /// <summary>
    /// The deal can't recover as it is: an automated deal that gives nothing back in the browser
    /// (server-made, or its copies forgotten by a reset), or any deal dealt for another recovery email
    /// than today's.  A password login deals it again, to the same holders, then writes the password
    /// copy.
    /// </summary>
    public bool DealNeedsDealing { get; init; }

    /// <summary>
    /// The identity's signing public key (a JWK) once the browser has stored one; null until then, and the browser
    /// makes the pair at a password login.
    /// </summary>
    public string SigningPublicKeyJwk { get; init; }

    /// <summary>
    /// With <see cref="SigningPublicKeyJwk"/>: the signing private key locked by the zero-knowledge master key, which
    /// the browser opens to lock a copy for an app that may sign.
    /// </summary>
    public string ZkMasterKeyEncryptedSigningPrivateKey { get; init; }
}

/// <summary>The recovery phrase, handed over once for the takeover.</summary>
public sealed class ZkPhraseHandoverResponse
{
    /// <summary>The 12 BIP39 words.</summary>
    public string Phrase { get; init; }
}

/// <summary>
/// What recovery with the phrase fetches, with no login: all of it is useless without the phrase.
/// </summary>
public sealed class ZkPhraseRecoveryResponse
{
    public string PhraseKeyEncryptedZkMasterKey { get; init; }
    public string PhraseKeyEncryptedPhrasePrivateKey { get; init; }

    /// <summary>For the reset: the browser seals the new password to it.</summary>
    public string PhrasePublicKeyJwk { get; init; }

    /// <summary>Null when no password login wrote it yet; the page then offers the reset.</summary>
    public string PhrasePublicKeyEncryptedPassword { get; init; }
}

/// <summary>The owner session's half of the browser's stored zero-knowledge master key (decision 8).</summary>
public sealed class ZkSessionKeyResponse
{
    public string SessionKey64 { get; init; }
}

/// <summary>A drive's key, for the browser to re-lock when it converts the drive (ZkDriveConversionService).</summary>
public sealed class ZkDriveKeyResponse
{
    public string StorageKey64 { get; init; }
}

/// <summary>
/// The check value of a recovery phrase: a hash of its 16 bytes, so a phrase typed in later can be
/// checked without the server seeing it.  The key is random, so the hash can't be reversed.  The
/// browser computes the same value.
/// </summary>
public static class RecoveryPhraseCheck
{
    private static readonly byte[] Prefix = "homebase-recovery-phrase-check".ToUtf8ByteArray();

    /// <summary>A SHA-256, in bytes.</summary>
    public const int Length = 32;

    public static string Compute(byte[] phraseKey) =>
        System.Security.Cryptography.SHA256.HashData(ByteArrayUtil.Combine(Prefix, phraseKey)).ToBase64();
}

/// <summary>
/// A drive's new keys, made in the browser.  The server never sees the drive key: it gets the key
/// locked by the zero-knowledge master key, the drive id encrypted with it (so a stale key is still
/// refused), and the new write-only key pair.
/// </summary>
public sealed class ZkConvertDriveRequest
{
    public string ZkMasterKeyEncryptedStorageKey { get; set; }

    /// <summary>AES-CBC of the drive id with the new drive key, as drive creation makes it.</summary>
    public string EncryptedIdIv64 { get; set; }

    public string EncryptedIdValue64 { get; set; }

    /// <summary>The write-only public key, as the browser exports ECC public keys.</summary>
    public string WriteOnlyPublicKeyJwk { get; set; }

    /// <summary>The write-only private key (PKCS8), locked by the new drive key.</summary>
    public string ZkStorageKeyEncryptedWriteOnlyPrivateKey { get; set; }

    public void Validate()
    {
        // The limits are the Drives columns'
        ZkBlob.AssertLocked(ZkMasterKeyEncryptedStorageKey, nameof(ZkMasterKeyEncryptedStorageKey), maxLength: 1024);
        ZkBlob.AssertBase64(EncryptedIdIv64, nameof(EncryptedIdIv64), exactLength: 16);
        ZkBlob.AssertBase64(EncryptedIdValue64, nameof(EncryptedIdValue64), maxLength: 1024);
        ZkBlob.AssertLocked(ZkStorageKeyEncryptedWriteOnlyPrivateKey, nameof(ZkStorageKeyEncryptedWriteOnlyPrivateKey), maxLength: 4096);
        ZkBlob.AssertPublicKey(WriteOnlyPublicKeyJwk, nameof(WriteOnlyPublicKeyJwk));
    }
}

/// <summary>
/// The browser's locked values are opaque here; only their shape is checked.  A locked value is
/// base64 of a 12-byte IV, the AES-GCM ciphertext and its 16-byte tag.  A sealed value is
/// <see cref="ZkSeal"/>'s.
/// </summary>
internal static class ZkBlob
{
    public const int KeyLength = 16;
    private const int MinLockedLength = 12 + 1 + 16;
    private const int DefaultMaxLength = 4096;

    public static void AssertSealedOrNull(string value64, string name)
    {
        if (value64 != null)
        {
            AssertSealed(value64, name);
        }
    }

    /// <summary>A non-empty sealed value.</summary>
    public static void AssertSealed(string value64, string name)
    {
        var bytes = AssertBase64(value64, name);
        if (!ZkSeal.IsSealed(bytes) || bytes.Length == ZkSeal.MinLength)
        {
            throw new OdinClientException($"{name} is not a sealed value", OdinClientErrorCode.ArgumentError);
        }
    }

    /// <summary>
    /// A P-384 public key as a JWK, the only curve the browser makes and seals with: one that
    /// <see cref="ZkSeal.RawPublicKey"/> reads (48-byte coordinates), with kty EC and a point on the
    /// curve.  So a key accepted here can always be read back.
    /// </summary>
    public static void AssertPublicKey(string jwk, string name)
    {
        OdinValidationUtils.AssertNotNullOrEmpty(jwk, name);
        try
        {
            ZkSeal.RawPublicKey(jwk);
            EccPublicKeyData.FromJwkPublicKey(jwk, 1);
            return;
        }
        catch (Exception)
        {
            // falls through to the refusal that names the field
        }

        throw new OdinClientException($"{name} is not a P-384 public key", OdinClientErrorCode.ArgumentError);
    }

    public static void AssertLocked(string value64, string name, int maxLength = DefaultMaxLength)
    {
        var bytes = AssertBase64(value64, name, maxLength: maxLength);
        if (bytes.Length < MinLockedLength)
        {
            throw new OdinClientException($"{name} is too short to be a locked value", OdinClientErrorCode.ArgumentError);
        }
    }

    public static byte[] AssertBase64(string value64, string name, int? exactLength = null, int maxLength = DefaultMaxLength)
    {
        OdinValidationUtils.AssertNotNullOrEmpty(value64, name);
        if (value64.Length > maxLength)
        {
            throw new OdinClientException($"{name} is longer than {maxLength}", OdinClientErrorCode.ArgumentError);
        }

        byte[] bytes;
        try
        {
            bytes = value64.FromBase64();
        }
        catch (FormatException)
        {
            throw new OdinClientException($"{name} is not base64", OdinClientErrorCode.ArgumentError);
        }

        if (exactLength.HasValue && bytes.Length != exactLength.Value)
        {
            throw new OdinClientException($"{name} must be {exactLength} bytes", OdinClientErrorCode.ArgumentError);
        }

        return bytes;
    }
}
