#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Services.Authorization.Apps;
using Odin.Services.Base;
using Odin.Services.Drives.FileSystem.Standard;
using Odin.Services.Drives.Management;
using Odin.Services.EncryptionKeyService;
using Odin.Services.Security.ZeroKnowledge;

namespace Odin.Services.Peer.Keys;

/// <summary>
/// Answers a connected identity's <c>POST /api/peer/v1/host/keys</c>: this identity's public keys, and the write-only key of
/// every drive the caller may write to, named by slug as <c>/apps/{appSlug}/drives/{driveSlug}</c> names it.  The keys are
/// public; the drive list is the caller's own grants.
/// </summary>
public class PeerKeysService(
    PublicPrivateKeyService identityKeys,
    IDriveManager driveManager,
    IAppRegistrationService appRegistrationService,
    StandardFileSystem fileSystem)
{
    public async Task<PeerKeysAnswer> GetKeysForCallerAsync(IOdinContext odinContext)
    {
        var keys = new List<PeerPublicKey>();
        AddIdentityKey(keys, PeerKeyKinds.IdentitySigning, await identityKeys.GetSigningPublicKeyAsync());
        AddIdentityKey(keys, PeerKeyKinds.IdentityOnline, await identityKeys.GetOnlineEccPublicKeyAsync());
        AddIdentityKey(keys, PeerKeyKinds.IdentityOffline, await identityKeys.GetOfflineEccPublicKeyAsync());

        // Many drives share an app: one lookup each
        var apps = new Dictionary<Guid, RedactedAppRegistration?>();
        foreach (var drive in (await driveManager.GetDrivesAsync(PageOptions.All, odinContext)).Results)
        {
            // A drive without an app has no slug to be named by
            if (drive.WriteOnlyKeyPair == null || !drive.DriveSlug.HasValue ||
                !await fileSystem.Storage.CanWriteToDrive(drive.Id, odinContext))
            {
                continue;
            }

            if (!apps.TryGetValue(drive.AppId, out var app))
            {
                app = apps[drive.AppId] = await appRegistrationService.GetAppRegistration(drive.AppId, odinContext);
            }

            if (app == null || !app.AppSlug.HasValue)
            {
                continue;
            }

            var rawKey = ZkSeal.RawPublicKey(drive.WriteOnlyKeyPair.PublicKeyJwk());
            keys.Add(new PeerPublicKey
            {
                Kind = PeerKeyKinds.DriveWriteOnly,
                Alg = PeerPublicKey.P384,
                Key = rawKey.ToBase64(),
                KeyId = DriveKeyId(rawKey),
                PublicKeyCrc32 = drive.WriteOnlyKeyPair.crc32c,
                AppSlug = app.AppSlug.ToString(),
                DriveSlug = drive.DriveSlug.ToString(),
                IsZeroKnowledge = drive.IsZeroKnowledge,
                SharingModel = drive.SharingModel,
                CallerMayWrite = true
            });
        }

        return new PeerKeysAnswer { Keys = keys };
    }

    /// <summary>A drive key's id: the one a value sealed to it carries</summary>
    public static string DriveKeyId(byte[] rawPublicKey) => $"zkseal1:{ZkSeal.KeyId(rawPublicKey)}";

    private static void AddIdentityKey(List<PeerPublicKey> keys, string kind, EccPublicKeyData? key)
    {
        if (key == null)
        {
            return;
        }

        keys.Add(new PeerPublicKey
        {
            Kind = kind,
            Alg = PeerPublicKey.P384,
            Key = ZkSeal.RawPublicKey(key.PublicKeyJwk()).ToBase64(),
            KeyId = $"crc32c:{key.crc32c}"
        });
    }
}
