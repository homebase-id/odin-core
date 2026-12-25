#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Storage.Cache;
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
/// so this identity and its apps seal to them without asking the identity first.  Only the server writes the file: it
/// asks the identity (<see cref="PeerKeysService"/>) on a contact sync, when a connection is accepted or completes, when a
/// send was refused (sealed to a key the drive doesn't hold, or for access), and when a drive-key lookup finds an answer
/// no send would correct.  Every refresh is best effort: a failure leaves the file as it was.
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
    TenantQuotaGuard quotaGuard,
    ITenantLevel1Cache<ContactKeysService> memory)
{
    public const int KeysFileType = 101;

    /// <summary>The payload holding the keys, <see cref="StoredKeys"/> as JSON</summary>
    public const string KeysPayloadKey = "pub_keys";

    /// <summary>How long a key the identity no longer gives stays in the file, marked retired</summary>
    public static readonly TimeSpan RetiredKeysKept = TimeSpan.FromDays(30);

    /// <summary>
    /// How long the key request waits.  Short, because two refreshes run inside a connection's handshake, while the
    /// other side waits for this one's answer: a request left to the default timeout could outlast that wait, and the
    /// other side would undo the connection this side has kept.  It also bounds an outbox worker's wait after a refused send.
    /// </summary>
    private static readonly TimeSpan KeysRequestTimeout = TimeSpan.FromSeconds(10);

    private const int MaxKeysPayloadBytes = 1024 * 1024;

    /// <summary>
    /// How long a keys file read from storage is kept in this node's memory.  It is kept by the file's version, so what
    /// is kept is never out of date: a file written again has another version.
    /// </summary>
    private static readonly TimeSpan ParsedKeysKept = TimeSpan.FromHours(1);

    /// <summary>
    /// How long a send's lookup (<c>sendingToDrive</c>) doesn't ask an identity again, kept in this node's memory, after
    /// it gave no answer to a keys request, or gave one that was no more use for that drive than the file: a send to
    /// someone whose server is down waits for the request once, not on every send, and a drive their answer doesn't list
    /// isn't asked for on every send.  A refresh that gets an answer ends the first.
    /// </summary>
    private static readonly TimeSpan NotAskedAgainFor = TimeSpan.FromMinutes(5);

    private static string NoAnswerKey(OdinId odinId) => $"no-answer:{odinId.DomainName}";

    private static string NoUseKey(OdinId odinId, Guid driveId) => $"no-use:{odinId.DomainName}:{driveId:N}";

    /// <summary>Test seam: a keys request to this identity fails, as when its server doesn't answer.</summary>
    internal static OdinId? UnreachableForTests;

    private static readonly TargetDrive Drive = ContactsApp.ContactDrive;
    private static Guid DriveId => Drive.Alias;

    public static Guid ToKeysUniqueId(OdinId odinId) => ContactGuid.ToGuidId("keys:" + odinId.DomainName);

    /// <summary>
    /// A connected identity's keys, from its keys file: asked of the identity first when there is none, or when
    /// <paramref name="usable"/> says the stored keys won't do.  Null when <paramref name="odinId"/> isn't connected, or
    /// nothing could be had.  With <paramref name="sendingToDrive"/>, as a send asks, an identity that was asked in the
    /// last minutes and gave no answer, or none of more use for that drive than the file, isn't asked again yet
    /// (<see cref="NotAskedAgainFor"/>).
    /// </summary>
    public async Task<StoredKeys?> GetConnectedAsync(OdinId odinId, IOdinContext odinContext, Func<StoredKeys, bool>? usable = null,
        Guid? sendingToDrive = null)
    {
        var icr = await circleNetworkService.GetIcrAsync(odinId, odinContext, overrideHack: true);
        if (!icr.IsConnected())
        {
            return null;
        }

        var stored = await ReadAsync(odinId, odinContext);
        if (stored != null && usable?.Invoke(stored) != false)
        {
            return stored;
        }

        if (sendingToDrive is { } driveId)
        {
            // Asked a moment ago, and nothing could be had: not asked again yet
            if ((await memory.TryGetAsync<bool>(NoAnswerKey(odinId))).HasValue)
            {
                return null;
            }

            // Asked a moment ago, and the answer was no more use than the file (it lists no such drive, say): not asked
            // again yet, and the file stands as it is
            if (stored != null && (await memory.TryGetAsync<bool>(NoUseKey(odinId, driveId))).HasValue)
            {
                return stored;
            }
        }

        var refreshed = await TryRefreshAsync(odinId, odinContext, token: null, icr);
        if (refreshed != null)
        {
            if (sendingToDrive is { } notListed && usable?.Invoke(refreshed) == false)
            {
                await memory.SetAsync(NoUseKey(odinId, notListed), true, NotAskedAgainFor);
            }

            return refreshed;
        }

        // A refresh that failed may have lost the race to write the file to another refresh (the connection's own, or
        // another send's), maybe on another node: then the file as it is now is the answer, if it will do
        var raced = await ReadAsync(odinId, odinContext, confirmAMiss: true);
        return raced != null && usable?.Invoke(raced) != false ? raced : null;
    }

    /// <summary>Whether this identity is connected to <paramref name="odinId"/></summary>
    public async Task<bool> IsConnectedAsync(OdinId odinId, IOdinContext odinContext) =>
        (await circleNetworkService.GetIcrAsync(odinId, odinContext, overrideHack: true)).IsConnected();

    /// <summary>
    /// The keys in <paramref name="odinId"/>'s keys file, asking no one; null when there is none or it can't be read,
    /// so a lookup asks the identity rather than failing.  <paramref name="confirmAMiss"/> checks a cached miss against
    /// the database, for a read right after another write may have added the file.
    /// </summary>
    private async Task<StoredKeys?> ReadAsync(OdinId odinId, IOdinContext odinContext, bool confirmAMiss = false)
    {
        try
        {
            var readContext = WriteContext(odinContext);
            var header = await fileSystem.Query.GetServerFileHeaderByClientUniqueIdSkippingFileAcl(DriveId, ToKeysUniqueId(odinId),
                readContext, confirmAMiss: confirmAMiss);
            return header == null ? null : await ReadStoredKeysAsync(header, readContext);
        }
        catch (Exception e)
        {
            logger.LogInformation(e, "The keys file of {odinId} could not be read", odinId);
            return null;
        }
    }

    /// <summary>
    /// Asks <paramref name="odinId"/> for its keys with <paramref name="token"/>, the connection's own, or else with
    /// one made from this identity's connection with it, when there is one.  The keys file as it is afterwards; null
    /// when nothing could be asked or the answer was refused.
    /// </summary>
    public Task<StoredKeys?> TryRefreshAsync(OdinId odinId, IOdinContext odinContext, ClientAuthenticationToken? token = null) =>
        TryRefreshAsync(odinId, odinContext, token, icr: null);

    private async Task<StoredKeys?> TryRefreshAsync(OdinId odinId, IOdinContext odinContext, ClientAuthenticationToken? token,
        IdentityConnectionRegistration? icr)
    {
        try
        {
            if (token == null)
            {
                icr ??= await circleNetworkService.GetIcrAsync(odinId, odinContext, overrideHack: true);
                if (!icr.IsConnected())
                {
                    return null;
                }

                // An app without a transit permission holds no connection key, and can't ask
                var icrKey = odinContext.PermissionsContext.GetIcrKey(failIfNotFound: false);
                if (icrKey == null)
                {
                    logger.LogDebug("Not refreshing the keys of {odinId}: the caller holds no connection key", odinId);
                    return null;
                }

                token = icr.CreateClientAuthToken(icrKey);
            }

            return await RefreshAsync(odinId, token, odinContext);
        }
        catch (Exception e)
        {
            logger.LogInformation(e, "Refreshing the keys of {odinId} failed; the keys file stays as it was", odinId);

            // Only when the identity itself gave no answer: not when this caller can't ask, or the answer couldn't be stored
            if (e is NoAnswerException)
            {
                await memory.SetAsync(NoAnswerKey(odinId), true, NotAskedAgainFor);
            }

            return null;
        }
    }

    /// <summary>The identity gave no keys when asked: unreachable, or it refused the request</summary>
    private sealed class NoAnswerException : OdinClientException
    {
        public NoAnswerException(string message) : base(message)
        {
        }

        public NoAnswerException(string message, Exception inner) : base(message, inner)
        {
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

    private async Task<StoredKeys> RefreshAsync(OdinId odinId, ClientAuthenticationToken token, IOdinContext odinContext)
    {
        if (UnreachableForTests == odinId)
        {
            throw new NoAnswerException($"{odinId} gave no keys ({nameof(UnreachableForTests)})");
        }

        Refit.ApiResponse<PeerKeysAnswer> response;
        try
        {
            var client = await odinHttpClientFactory.CreateClientUsingAccessTokenAsync<IPeerKeysHttpClient>(odinId, token,
                timeout: KeysRequestTimeout);
            response = await client.GetKeys();
        }
        catch (Exception e)
        {
            throw new NoAnswerException($"{odinId} gave no keys ({e.Message})", e);
        }

        if (!response.IsSuccessStatusCode || response.Content == null)
        {
            throw new NoAnswerException($"{odinId} gave no keys ({response.StatusCode})");
        }

        // A newer format is one this server would misread
        if (response.Content.Format != PeerKeysAnswer.CurrentFormat)
        {
            throw new OdinClientException($"{odinId} gave its keys in format {response.Content.Format}");
        }

        await memory.RemoveAsync(NoAnswerKey(odinId));

        var writeContext = WriteContext(odinContext);
        var existing = await fileSystem.Query.GetServerFileHeaderByClientUniqueIdSkippingFileAcl(DriveId, ToKeysUniqueId(odinId),
            writeContext, confirmAMiss: true);
        var stored = existing == null ? null : await ReadStoredKeysAsync(existing, writeContext);
        // A key this server couldn't use isn't stored: a lookup of its drive would fail on it until the next refresh
        var wellFormed = new PeerKeysAnswer { Keys = response.Content.Keys.Where(k => k.IsWellFormed()).ToList() };
        var merged = Merge(stored, wellFormed, UnixTimeUtc.Now());
        if (stored != null && merged.Keys.SequenceEqual(stored.Keys))
        {
            return stored;
        }

        // Kept readable: an answer too big to read back would be written again on every refresh
        var bytes = OdinSystemSerializer.Serialize(merged).ToUtf8ByteArray();
        if (bytes.Length > MaxKeysPayloadBytes)
        {
            throw new OdinClientException($"{odinId} gave {merged.Keys.Count} keys, more than a keys file holds");
        }

        await quotaGuard.AssertCanAddPayloadBytesAsync(bytes.Length);
        var versionTag = await WriteAsync(odinId, existing, bytes, writeContext);
        return merged with { VersionTag = versionTag };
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
        // Read from storage once for each version of the file: a send asks for it once for every recipient
        var cacheKey = $"{header.FileMetadata.File.FileId}:{header.FileMetadata.VersionTag}";
        var kept = await memory.TryGetAsync<StoredKeys>(cacheKey);
        if (kept.HasValue)
        {
            return kept.Value;
        }

        try
        {
            using var stream = await fileSystem.Storage.GetPayloadStreamAsync(header.FileMetadata.File, KeysPayloadKey, null,
                writeContext);
            if (stream == null)
            {
                return null;
            }

            var bytes = await stream.ReadAllBytesAsync(MaxKeysPayloadBytes);
            var stored = OdinSystemSerializer.Deserialize<StoredKeys>(bytes.ToStringFromUtf8Bytes());
            if (stored == null)
            {
                return null;
            }

            // An explicit "keys": null reads as none, so the keys are never null past here
            stored = stored with { VersionTag = header.FileMetadata.VersionTag, Keys = stored.Keys ?? [] };
            await memory.SetAsync(cacheKey, stored, ParsedKeysKept, EntrySize.Medium);
            return stored;
        }
        catch (Exception e)
        {
            // Missing, too big or unreadable: overwritten with the fresh answer rather than left stuck
            logger.LogInformation(e, "The keys file {file} could not be read; it is written again", header.FileMetadata.File);
            return null;
        }
    }

    /// <summary>Writes the keys file, and returns its new version tag</summary>
    private async Task<Guid> WriteAsync(OdinId odinId, ServerFileHeader? existing, byte[] keysJson, IOdinContext writeContext)
    {
        var versionTag = SequentialGuid.CreateGuid();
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
                    writeContext, StagingArea.Upload, useThisVersionTag: versionTag);
                return versionTag;
            }

            await fileSystem.Storage.UpdateBatchAsync(file, file, new BatchUpdateManifest
            {
                NewVersionTag = versionTag,
                KeyHeader = KeyHeader.Empty(),
                FileMetadata = metadata,
                ServerMetadata = serverMetadata,
                PayloadInstruction =
                    [new PayloadInstruction { Key = KeysPayloadKey, OperationType = PayloadUpdateOperationType.AppendOrOverwrite }]
            }, writeContext, markComplete: null, sourceArea: StagingArea.Upload);
            return versionTag;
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
public record StoredKeys
{
    /// <summary>
    /// The keys file's version tag when these keys were read or written, so a client that got them from the keys route
    /// knows the file when it syncs; not in the payload itself
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? VersionTag { get; init; }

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
        keys.Keys.FirstOrDefault(k => k.IsLiveDriveKey && k.AppSlug == appSlug.ToString() && k.DriveSlug == driveSlug.ToString());

    /// <summary>The live write-only key of the drive <paramref name="driveId"/>, if the keys hold one</summary>
    public static StoredKey? DriveKey(StoredKeys keys, Guid driveId) =>
        keys.Keys.FirstOrDefault(k => k.IsLiveDriveKey && k.DriveId == driveId);

    private bool IsLiveDriveKey => Kind == PeerKeyKinds.DriveWriteOnly && Retired == null;
}
