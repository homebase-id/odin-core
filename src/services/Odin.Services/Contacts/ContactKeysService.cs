#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Time;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Drives.FileSystem.Standard;
using Odin.Services.Membership.Connections;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Incoming.Drive.Query;
using Odin.Services.Peer.Keys;
using Odin.Services.Registry;
using Odin.Services.Security.ZeroKnowledge;

namespace Odin.Services.Contacts;

/// <summary>
/// A connected identity's public keys, kept on the Contacts drive in a keys file beside its contact (docs/contact-keys.md),
/// so apps seal to them without asking the identity first.  Only the server writes the file: it asks the identity
/// (<see cref="PeerKeysService"/>) on a contact sync, when a connection completes, and when a send was refused for being
/// sealed to a key the identity's drive doesn't hold.  Every refresh is best effort: a failure leaves the file as it was.
/// </summary>
/// <remarks>
/// The file is not encrypted (the keys are public), so the server writes it with no drive key, from a background
/// worker too.
/// </remarks>
public class ContactKeysService(
    ILogger<ContactKeysService> logger,
    StandardFileSystem fileSystem,
    CircleNetworkService circleNetworkService,
    IOdinHttpClientFactory odinHttpClientFactory,
    TenantQuotaGuard quotaGuard)
{
    public const int KeysFileType = 101;

    /// <summary>The payload holding the keys, <see cref="StoredKeys"/> as JSON</summary>
    public const string KeysPayloadKey = "pub_keys";

    /// <summary>How long a key the identity no longer gives stays in the file, marked retired</summary>
    public static readonly TimeSpan RetiredKeysKept = TimeSpan.FromDays(30);

    /// <summary>
    /// How long the key request waits.  Short, because two refreshes run inside a connection's handshake, while the
    /// other side waits for this one's answer: a request left to the default timeout could outlast that wait, and the
    /// other side would undo the connection this side has kept.  It also bounds an outbox worker's wait after a 93.
    /// </summary>
    private static readonly TimeSpan KeysRequestTimeout = TimeSpan.FromSeconds(10);

    private const int MaxKeysPayloadBytes = 1024 * 1024;

    private static readonly TargetDrive Drive = ContactsApp.ContactDrive;
    private static Guid DriveId => Drive.Alias;

    public static Guid ToKeysUniqueId(OdinId odinId) => ContactGuid.ToGuidId("keys:" + odinId.DomainName);

    /// <summary>
    /// A connected identity's keys, from its keys file, asked of the identity first when there is none.  Null when
    /// <paramref name="odinId"/> isn't connected, or nothing could be had.
    /// </summary>
    public async Task<StoredKeys?> GetConnectedAsync(OdinId odinId, IOdinContext odinContext)
    {
        if (!await IsConnectedAsync(odinId, odinContext))
        {
            return null;
        }

        if (await ReadAsync(odinId, odinContext) is { } stored)
        {
            return stored;
        }

        await TryRefreshAsync(odinId, odinContext);
        return await ReadAsync(odinId, odinContext);
    }

    /// <summary>
    /// The live key of a connected identity's drive at <c>/apps/{appSlug}/drives/{driveSlug}</c>, from its keys file.  An
    /// entry saying the drive is zero knowledge and the caller may write is used as it is: if that has changed, the
    /// identity refuses the next send (93 or 40), and the refusal refreshes the file.  Any other answer is one no send
    /// would correct, so the file is refreshed first.  Null when <paramref name="odinId"/> isn't connected, or the
    /// fresh file doesn't list the drive: none by that address, or one the caller may not write.
    /// </summary>
    public async Task<StoredKey?> GetDriveKeyAsync(OdinId odinId, OdinSlug appSlug, OdinSlug driveSlug, IOdinContext odinContext)
    {
        if (!await IsConnectedAsync(odinId, odinContext))
        {
            return null;
        }

        var stored = await ReadAsync(odinId, odinContext);
        if (stored != null && StoredKey.DriveKey(stored, appSlug, driveSlug) is { IsZeroKnowledge: true, CallerMayWrite: true } key)
        {
            return key;
        }

        await TryRefreshAsync(odinId, odinContext);
        var fresh = await ReadAsync(odinId, odinContext);
        return fresh == null ? null : StoredKey.DriveKey(fresh, appSlug, driveSlug);
    }

    private async Task<bool> IsConnectedAsync(OdinId odinId, IOdinContext odinContext) =>
        (await circleNetworkService.GetIcrAsync(odinId, odinContext, overrideHack: true)).IsConnected();

    /// <summary>The keys in <paramref name="odinId"/>'s keys file, asking no one; null when there is none</summary>
    public async Task<StoredKeys?> ReadAsync(OdinId odinId, IOdinContext odinContext)
    {
        var readContext = WriteContext(odinContext);
        var header = await fileSystem.Query.GetServerFileHeaderByClientUniqueIdSkippingFileAcl(DriveId, ToKeysUniqueId(odinId),
            readContext);
        return header == null ? null : await ReadStoredKeysAsync(header, readContext);
    }

    /// <summary>
    /// Asks <paramref name="odinId"/> for its keys with <paramref name="token"/>, the connection's own, or else with
    /// one made from this identity's connection with it, when there is one
    /// </summary>
    public async Task TryRefreshAsync(OdinId odinId, IOdinContext odinContext, ClientAuthenticationToken? token = null)
    {
        try
        {
            if (token == null)
            {
                var icr = await circleNetworkService.GetIcrAsync(odinId, odinContext, overrideHack: true);
                if (!icr.IsConnected())
                {
                    return;
                }

                // An app without a transit permission holds no connection key, and can't ask
                var icrKey = odinContext.PermissionsContext.GetIcrKey(failIfNotFound: false);
                if (icrKey == null)
                {
                    logger.LogDebug("Not refreshing the keys of {odinId}: the caller holds no connection key", odinId);
                    return;
                }

                token = icr.CreateClientAuthToken(icrKey);
            }

            await RefreshAsync(odinId, token, odinContext);
        }
        catch (Exception e)
        {
            logger.LogInformation(e, "Refreshing the keys of {odinId} failed; the keys file stays as it was", odinId);
        }
    }

    /// <summary>
    /// Deletes the keys file of the contact <paramref name="contactUniqueId"/>, if it has one.  Best effort: a later
    /// refresh writes the file again anyway.
    /// </summary>
    public async Task TryDeleteForContactAsync(Guid contactUniqueId, IOdinContext odinContext)
    {
        try
        {
            await DeleteForContactAsync(contactUniqueId, odinContext);
        }
        catch (Exception e)
        {
            logger.LogInformation(e, "Deleting the keys file of contact {contact} failed", contactUniqueId);
        }
    }

    private async Task DeleteForContactAsync(Guid contactUniqueId, IOdinContext odinContext)
    {
        var writeContext = WriteContext(odinContext);
        var found = await fileSystem.Query.GetBatch(DriveId,
            new FileQueryParams { FileType = [KeysFileType], GroupId = [contactUniqueId], FileState = [FileState.Active] },
            new QueryBatchResultOptions { MaxRecords = 10, IncludeHeaderContent = false, ExcludePreviewThumbnail = true },
            writeContext);

        foreach (var file in found.SearchResults ?? [])
        {
            await fileSystem.Storage.SoftDeleteLongTermFile(new InternalDriveFileId(DriveId, file.FileId), writeContext, null);
        }
    }

    private async Task RefreshAsync(OdinId odinId, ClientAuthenticationToken token, IOdinContext odinContext)
    {
        var client = await odinHttpClientFactory.CreateClientUsingAccessTokenAsync<IPeerKeysHttpClient>(odinId, token,
            timeout: KeysRequestTimeout);
        var response = await client.GetKeys();
        if (!response.IsSuccessStatusCode || response.Content == null)
        {
            throw new OdinClientException($"{odinId} gave no keys ({response.StatusCode})");
        }

        // A newer format is one this server would misread
        if (response.Content.Format != PeerKeysAnswer.CurrentFormat)
        {
            throw new OdinClientException($"{odinId} gave its keys in format {response.Content.Format}");
        }

        var writeContext = WriteContext(odinContext);
        var existing = await fileSystem.Query.GetServerFileHeaderByClientUniqueIdSkippingFileAcl(DriveId, ToKeysUniqueId(odinId),
            writeContext, confirmAMiss: true);
        var stored = existing == null ? null : await ReadStoredKeysAsync(existing, writeContext);
        var merged = Merge(stored, response.Content, UnixTimeUtc.Now());
        if (stored != null && merged.Keys.SequenceEqual(stored.Keys))
        {
            return;
        }

        // Kept readable: an answer too big to read back would be written again on every refresh
        var bytes = OdinSystemSerializer.Serialize(merged).ToUtf8ByteArray();
        if (bytes.Length > MaxKeysPayloadBytes)
        {
            throw new OdinClientException($"{odinId} gave {merged.Keys.Count} keys, more than a keys file holds");
        }

        await quotaGuard.AssertCanAddPayloadBytesAsync(bytes.Length);
        await WriteAsync(odinId, existing, bytes, writeContext);
    }

    /// <summary>
    /// The keys <paramref name="answer"/> gives, and each stored one it no longer gives, retired from when it was first
    /// missed until <see cref="RetiredKeysKept"/> later
    /// </summary>
    public static StoredKeys Merge(StoredKeys? stored, PeerKeysAnswer answer, UnixTimeUtc now)
    {
        var keys = answer.Keys.Select(key => new StoredKey(key)).ToList();
        var given = keys.Select(k => k.KeyId).ToHashSet();

        foreach (var old in stored?.Keys ?? [])
        {
            if (given.Contains(old.KeyId))
            {
                continue;
            }

            if (old.Retired == null)
            {
                keys.Add(old with { Retired = now });
            }
            else if (now - old.Retired.Value < RetiredKeysKept)
            {
                keys.Add(old);
            }
        }

        // In one order, so the same keys in another order from the identity aren't a change
        return new StoredKeys { Keys = keys.OrderBy(k => k.KeyId, StringComparer.Ordinal).ToList() };
    }

    private async Task<StoredKeys?> ReadStoredKeysAsync(ServerFileHeader header, IOdinContext writeContext)
    {
        try
        {
            using var stream = await fileSystem.Storage.GetPayloadStreamAsync(header.FileMetadata.File, KeysPayloadKey, null,
                writeContext);
            if (stream == null)
            {
                return null;
            }

            var bytes = await stream.ReadAllBytesAsync(MaxKeysPayloadBytes);
            return OdinSystemSerializer.Deserialize<StoredKeys>(bytes.ToStringFromUtf8Bytes());
        }
        catch (Exception e)
        {
            // Missing, too big or unreadable: overwritten with the fresh answer rather than left stuck
            logger.LogInformation(e, "The keys file {file} could not be read; it is written again", header.FileMetadata.File);
            return null;
        }
    }

    private async Task WriteAsync(OdinId odinId, ServerFileHeader? existing, byte[] keysJson, IOdinContext writeContext)
    {
        var file = existing?.FileMetadata.File ?? await fileSystem.Storage.CreateInternalFileId(DriveId, writeContext);
        var payload = await StagePayloadAsync(file, keysJson, writeContext);
        try
        {
            var metadata = new FileMetadata(file)
            {
                AppData = new AppFileMetaData
                {
                    FileType = KeysFileType,
                    UniqueId = ToKeysUniqueId(odinId),
                    GroupId = ContactService.ToContactUniqueId(odinId),
                    Content = OdinSystemSerializer.Serialize(new KeysFileContent { OdinId = odinId.DomainName })
                },
                IsEncrypted = false,
                VersionTag = existing?.FileMetadata.VersionTag,
                Payloads = [payload]
            };

            var serverMetadata = new ServerMetadata
            {
                AccessControlList = AccessControlList.OwnerOnly,
                AllowDistribution = false
            };

            if (existing == null)
            {
                await fileSystem.Storage.CommitNewFile(file, KeyHeader.Empty(), metadata, serverMetadata, ignorePayload: false,
                    writeContext, StagingArea.Upload);
                return;
            }

            await fileSystem.Storage.UpdateBatchAsync(file, file, new BatchUpdateManifest
            {
                NewVersionTag = SequentialGuid.CreateGuid(),
                KeyHeader = KeyHeader.Empty(),
                FileMetadata = metadata,
                ServerMetadata = serverMetadata,
                PayloadInstruction =
                    [new PayloadInstruction { Key = KeysPayloadKey, OperationType = PayloadUpdateOperationType.AppendOrOverwrite }]
            }, writeContext, markComplete: null, sourceArea: StagingArea.Upload);
        }
        finally
        {
            await fileSystem.Storage.CleanupUploadTemporaryFiles(file, [payload], writeContext);
        }
    }

    private async Task<PayloadDescriptor> StagePayloadAsync(InternalDriveFileId file, byte[] keysJson, IOdinContext writeContext)
    {
        var uid = UnixTimeUtcUnique.Now();
        var extension = TenantPathManager.GetBasePayloadFileNameAndExtension(KeysPayloadKey, uid);
        var bytesWritten = await fileSystem.Storage.WriteUploadStream(file, extension, new MemoryStream(keysJson), writeContext);

        return new PayloadDescriptor
        {
            Key = KeysPayloadKey,
            Uid = uid,
            Iv = new byte[16],
            ContentType = "application/json",
            BytesWritten = bytesWritten,
            LastModified = UnixTimeUtc.Now(),
            Thumbnails = []
        };
    }

    // The server writes the file for the owner, from a request or a background worker that may hold no grant on the
    // drive; the file is not encrypted, so no drive key is needed
    private static IOdinContext WriteContext(IOdinContext odinContext) =>
        OdinContextUpgrades.UpgradeToByPassAclCheck(Drive, DrivePermission.ReadWrite, odinContext);
}

/// <summary>The keys file's content: which identity's keys it holds</summary>
public class KeysFileContent
{
    public int Format { get; init; } = PeerKeysAnswer.CurrentFormat;
    public string OdinId { get; init; } = "";
}

/// <summary>The keys file's <see cref="ContactKeysService.KeysPayloadKey"/> payload</summary>
public class StoredKeys
{
    public int Format { get; init; } = PeerKeysAnswer.CurrentFormat;
    public List<StoredKey> Keys { get; init; } = [];
}

/// <summary>A key as the identity gave it, and when it stopped giving it</summary>
public record StoredKey : PeerPublicKey
{
    public StoredKey()
    {
    }

    public StoredKey(PeerPublicKey given) : base(given)
    {
    }

    /// <summary>Set once the identity no longer gives the key: a value sealed to it may still be opened, a new one shouldn't be</summary>
    public UnixTimeUtc? Retired { get; init; }

    /// <summary>The live write-only key of the drive at <c>/apps/{appSlug}/drives/{driveSlug}</c>, if the keys hold one</summary>
    public static StoredKey? DriveKey(StoredKeys keys, OdinSlug appSlug, OdinSlug driveSlug) =>
        keys.Keys.FirstOrDefault(k => k.Kind == PeerKeyKinds.DriveWriteOnly && k.Retired == null &&
                                      k.AppSlug == appSlug.ToString() && k.DriveSlug == driveSlug.ToString());

    /// <summary>A drive key as the per-drive public-key answer gives it</summary>
    public DrivePublicKeyResponse ToDrivePublicKeyResponse()
    {
        var raw = Convert.FromBase64String(Key);
        var x = Base64UrlEncoder.Encode(raw[1..(1 + ZkSeal.CoordinateLength)]);
        var y = Base64UrlEncoder.Encode(raw[(1 + ZkSeal.CoordinateLength)..]);
        var key = EccPublicKeyData.FromJwkPublicKey(JsonSerializer.Serialize(new { kty = "EC", crv = Alg, x, y }));
        return new DrivePublicKeyResponse
        {
            PublicKeyJwk = key.PublicKeyJwk(),
            PublicKeyCrc32 = key.crc32c,
            IsZeroKnowledge = IsZeroKnowledge ?? false,
            SharingModel = SharingModel ?? default,
            CallerMayWrite = CallerMayWrite ?? false
        };
    }
}
