#nullable enable
using System;
using System.Collections.Generic;
using Odin.Services.Drives;
using Odin.Services.Security.ZeroKnowledge;

namespace Odin.Services.Peer.Keys;

/// <summary>
/// A connected identity's public keys, as it gives them to the caller: its identity keys and the write-only key of each
/// drive the caller may write to (docs/contact-keys.md).  Readers ignore fields they don't know; new fields join
/// format 1, and only a change an old reader would misread raises it.
/// </summary>
public class PeerKeysAnswer
{
    public const int CurrentFormat = 1;

    public int Format { get; init; } = CurrentFormat;

    public List<PeerPublicKey> Keys { get; init; } = [];
}

/// <summary>One public key.  The drive fields are set only on a <see cref="PeerKeyKinds.DriveWriteOnly"/> key.</summary>
public record PeerPublicKey
{
    public const string P384 = "P-384";

    /// <summary>One of <see cref="PeerKeyKinds"/></summary>
    public string Kind { get; init; } = "";

    /// <summary>The curve: <see cref="P384"/></summary>
    public string Alg { get; init; } = "";

    /// <summary>Base64 of the raw public key: for P-384 the uncompressed point, <c>0x04 ‖ x ‖ y</c></summary>
    public string Key { get; init; } = "";

    /// <summary>
    /// Opaque; equal ids are the same key.  A drive key's is <c>zkseal1:</c> and the id a value sealed to it carries;
    /// an identity key's is <c>crc32c:</c> and its CRC.
    /// </summary>
    public string KeyId { get; init; } = "";

    /// <summary>
    /// A drive key's CRC as the per-drive public-key answer gives it (<c>DrivePublicKeyResponse.PublicKeyCrc32</c>),
    /// which is taken over the server's own encoding of the key, so can't be computed from <see cref="Key"/>
    /// </summary>
    public uint? PublicKeyCrc32 { get; init; }

    /// <summary>The drive's id (its alias): what a send to the drive names it by, on any identity</summary>
    public Guid? DriveId { get; init; }

    /// <summary>The app the drive belongs to; none for a drive without an app</summary>
    public Guid? AppId { get; init; }

    /// <summary>The app's and the drive's slugs, as <c>/apps/{appSlug}/drives/{driveSlug}</c> names it; each missing when it has none</summary>
    public string? AppSlug { get; init; }
    public string? DriveSlug { get; init; }
    public bool? IsZeroKnowledge { get; init; }
    public DriveSharingModel? SharingModel { get; init; }
    public bool? CallerMayWrite { get; init; }

    /// <summary>
    /// Whether the drive is a community channel, which takes no sealed file: the one drive a sender's server doesn't seal
    /// a file's key to.  Missing counts as false.
    /// </summary>
    public bool? IsCommunityChannel { get; init; }

    /// <summary>The key as a JWK, to seal to; of a key that <see cref="IsWellFormed"/></summary>
    public string PublicKeyJwk() => ZkSeal.PublicKeyJwk(Convert.FromBase64String(Key));

    /// <summary>Whether this is a key this server can use: a P-384 key, its 97-byte uncompressed point, with an id</summary>
    public bool IsWellFormed()
    {
        if (Alg != P384 || string.IsNullOrEmpty(KeyId))
        {
            return false;
        }

        try
        {
            var raw = Convert.FromBase64String(Key);
            return raw.Length == ZkSeal.PublicKeyLength && raw[0] == 0x04;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

public static class PeerKeyKinds
{
    public const string IdentitySigning = "identitySigning";
    public const string IdentityOnline = "identityOnline";
    public const string IdentityOffline = "identityOffline";
    public const string DriveWriteOnly = "driveWriteOnly";
}
