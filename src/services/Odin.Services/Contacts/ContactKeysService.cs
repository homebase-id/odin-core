#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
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
using Odin.Services.Peer.Keys;
using Odin.Services.Registry;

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
    IOdinHttpClientFactory odinHttpClientFactory)
{
    public const int KeysFileType = 101;

    /// <summary>The payload holding the keys, <see cref="StoredKeys"/> as JSON</summary>
    public const string KeysPayloadKey = "pub_keys";

    /// <summary>How long a key the identity no longer gives stays in the file, marked retired</summary>
    public static readonly TimeSpan RetiredKeysKept = TimeSpan.FromDays(30);

    private const int MaxKeysPayloadBytes = 1024 * 1024;

    private static readonly TargetDrive Drive = ContactsApp.ContactDrive;
    private static Guid DriveId => Drive.Alias;

    public static Guid ToKeysUniqueId(OdinId odinId) => ContactGuid.ToGuidId("keys:" + odinId.DomainName);

    /// <summary>Asks <paramref name="odinId"/> through this identity's connection with it, when there is one</summary>
    public async Task TryRefreshAsync(OdinId odinId, IOdinContext odinContext)
    {
        try
        {
            var icr = await circleNetworkService.GetIcrAsync(odinId, odinContext, overrideHack: true);
            if (!icr.IsConnected())
            {
                return;
            }

            await RefreshAsync(odinId, icr.CreateClientAuthToken(odinContext.PermissionsContext.GetIcrKey()), odinContext);
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "Refreshing the keys of {odinId} failed; the keys file stays as it was", odinId);
        }
    }

    /// <summary>Asks <paramref name="odinId"/> with <paramref name="token"/>, the connection's own</summary>
    public async Task TryRefreshAsync(OdinId odinId, ClientAuthenticationToken token, IOdinContext odinContext)
    {
        try
        {
            await RefreshAsync(odinId, token, odinContext);
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "Refreshing the keys of {odinId} failed; the keys file stays as it was", odinId);
        }
    }

    /// <summary>Deletes the keys file of the contact <paramref name="contactUniqueId"/>, if it has one</summary>
    public async Task DeleteForContactAsync(Guid contactUniqueId, IOdinContext odinContext)
    {
        var writeContext = WriteContext(odinContext);
        var found = await fileSystem.Query.GetBatch(DriveId,
            new FileQueryParams { FileType = [KeysFileType], GroupId = [contactUniqueId] },
            new QueryBatchResultOptions { MaxRecords = 10, IncludeHeaderContent = false, ExcludePreviewThumbnail = true },
            writeContext);

        foreach (var file in found.SearchResults ?? [])
        {
            await fileSystem.Storage.SoftDeleteLongTermFile(new InternalDriveFileId(DriveId, file.FileId), writeContext, null);
        }
    }

    private async Task RefreshAsync(OdinId odinId, ClientAuthenticationToken token, IOdinContext odinContext)
    {
        var client = await odinHttpClientFactory.CreateClientUsingAccessTokenAsync<IPeerKeysHttpClient>(odinId, token);
        var response = await client.GetKeys();
        if (!response.IsSuccessStatusCode || response.Content == null)
        {
            throw new OdinClientException($"{odinId} gave no keys ({response.StatusCode})");
        }

        var writeContext = WriteContext(odinContext);
        var existing = await GetForWritingAsync(odinId, writeContext);
        var stored = existing == null ? null : await ReadStoredKeysAsync(existing, writeContext);
        var merged = Merge(stored, response.Content, UnixTimeUtc.Now());

        var bytes = OdinSystemSerializer.Serialize(merged).ToUtf8ByteArray();
        if (stored != null && bytes.SequenceEqual(OdinSystemSerializer.Serialize(stored).ToUtf8ByteArray()))
        {
            return;
        }

        await WriteAsync(odinId, existing, bytes, writeContext);
    }

    /// <summary>
    /// The keys <paramref name="answer"/> gives, and each stored one it no longer gives, retired from when it was first
    /// missed until <see cref="RetiredKeysKept"/> later
    /// </summary>
    public static StoredKeys Merge(StoredKeys? stored, PeerKeysAnswer answer, UnixTimeUtc now)
    {
        var keys = answer.Keys.Select(StoredKey.From).ToList();
        var given = keys.Select(k => k.KeyId).ToHashSet();

        foreach (var old in stored?.Keys ?? [])
        {
            if (given.Contains(old.KeyId))
            {
                continue;
            }

            var retired = old.Retired ?? now;
            if (now.milliseconds - retired.milliseconds < (long)RetiredKeysKept.TotalMilliseconds)
            {
                keys.Add(old.RetiredAt(retired));
            }
        }

        return new StoredKeys { Keys = keys };
    }

    private async Task<ServerFileHeader?> GetForWritingAsync(OdinId odinId, IOdinContext writeContext)
    {
        var match = await fileSystem.Query.GetFileByClientUniqueIdForWriting(DriveId, ToKeysUniqueId(odinId), writeContext,
            confirmAMiss: true);
        return match == null
            ? null
            : await fileSystem.Storage.GetServerFileHeaderForWriting(new InternalDriveFileId(DriveId, match.FileId), writeContext);
    }

    private async Task<StoredKeys?> ReadStoredKeysAsync(ServerFileHeader header, IOdinContext writeContext)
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
public class StoredKey : PeerPublicKey
{
    /// <summary>Set once the identity no longer gives the key: a value sealed to it may still be opened, a new one shouldn't be</summary>
    public UnixTimeUtc? Retired { get; init; }

    public static StoredKey From(PeerPublicKey key) => new()
    {
        Kind = key.Kind, Alg = key.Alg, Key = key.Key, KeyId = key.KeyId, AppSlug = key.AppSlug, DriveSlug = key.DriveSlug,
        IsZeroKnowledge = key.IsZeroKnowledge, SharingModel = key.SharingModel, CallerMayWrite = key.CallerMayWrite
    };

    public StoredKey RetiredAt(UnixTimeUtc retired) => new()
    {
        Kind = Kind, Alg = Alg, Key = Key, KeyId = KeyId, AppSlug = AppSlug, DriveSlug = DriveSlug,
        IsZeroKnowledge = IsZeroKnowledge, SharingModel = SharingModel, CallerMayWrite = CallerMayWrite, Retired = retired
    };
}
