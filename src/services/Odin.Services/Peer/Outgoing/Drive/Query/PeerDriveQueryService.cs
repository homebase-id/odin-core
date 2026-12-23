using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Storage;
using Odin.Core.Storage.Cache;
using Odin.Core.Time;
using Odin.Core.Util;
using Odin.Services.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Contacts;
using Odin.Services.Base.SharedTypes;
using Odin.Services.Configuration;
using Odin.Services.Drives;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Membership.Connections;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Incoming.Drive.Query;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Services.Util;
using Refit;

namespace Odin.Services.Peer.Outgoing.Drive.Query;

/// <summary>
/// Executes query functionality on connected identity hosts
/// </summary>
public class PeerDriveQueryService(
    ILogger<PeerDriveQueryService> logger,
    IOdinHttpClientFactory odinHttpClientFactory,
    CircleNetworkService circleNetworkService,
    OdinConfiguration odinConfiguration,
    ITenantLevel2Cache<PeerDriveQueryService> cache,
    ContactKeysService contactKeysService)
{
    private static readonly TimeSpan AddressCacheTtl = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Asks <paramref name="odinId"/> what <c>/apps/{appSlug}/drives/{driveSlug}</c> names on its side,
    /// so a caller can address a remote drive without both hosts sharing hardcoded guid constants.
    /// Throws when nothing there answers to that address.
    /// </summary>
    /// <remarks>
    /// Cached because the answer is stable: a slug is immutable once written, and it resolves to a
    /// drive id that is likewise fixed.  Keyed by recipient and address only -- the remote decides what
    /// this identity may see, and that decision is per identity, which is exactly the scope of a tenant
    /// cache.  Only successes are cached: a miss can become a hit as soon as the remote creates the
    /// drive, and caching that would strand the caller for the TTL.
    /// </remarks>
    public async Task<TargetDrive> ResolveRemoteDriveAsync(OdinId odinId, OdinSlug appSlug, OdinSlug driveSlug,
        IOdinContext odinContext)
    {
        // Either transit permission, not Read alone: resolution serves the write routes too, and a
        // caller that may send to a remote drive but not read from it must still be able to name it.
        AssertEitherTransitKey("Resolving a peer drive address", odinContext);

        OdinSlug.Required(appSlug, nameof(appSlug));
        OdinSlug.Required(driveSlug, nameof(driveSlug));

        var cacheKey = $"peer-drive-address:{odinId}:{appSlug}:{driveSlug}";
        var cached = await cache.TryGetAsync<TargetDrive>(cacheKey);
        if (cached.HasValue && cached.Value != null)
        {
            return cached.Value;
        }

        var (_, httpClient) = await CreateClientAsync(odinId, null, odinContext);

        var request = new ResolveDriveAddressRequest
        {
            AppSlug = appSlug,
            DriveSlug = driveSlug
        };

        ApiResponse<PerimeterDriveData> response = null;
        try
        {
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () => { response = await httpClient.ResolveDriveAddress(request); });
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }

        // A 404 here is the remote saying "nothing of mine answers to that", which includes drives the
        // caller may not read -- the perimeter does not distinguish the two, so neither can this.
        if (response?.StatusCode == HttpStatusCode.NotFound)
        {
            throw new OdinClientException($"{odinId} has no drive at /apps/{appSlug}/drives/{driveSlug}",
                OdinClientErrorCode.InvalidDrive);
        }

        await HandleInvalidResponseAsync(odinId, response, odinContext);

        var targetDrive = response.Content?.TargetDrive;
        if (targetDrive == null)
        {
            throw new OdinClientException($"{odinId} has no drive at /apps/{appSlug}/drives/{driveSlug}",
                OdinClientErrorCode.InvalidDrive);
        }

        await cache.SetAsync(cacheKey, targetDrive, AddressCacheTtl);
        return targetDrive;
    }

    /// <summary>
    /// The write-only public key of <paramref name="odinId"/>'s <c>/apps/{appSlug}/drives/{driveSlug}</c>, so this
    /// identity can seal a deposit to a drive it may write but never read, or a key for that identity to open (a
    /// Private Share circle key).  <paramref name="fresh"/> for a check that must not go by a copy.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A connected identity's comes from its keys file (docs/contact-keys.md), anyone else's from the identity.
    /// </para>
    /// <para>
    /// An answer is kept, and a keys file's used as it is, only when a later send would correct it
    /// (<see cref="IsCorrectedBySend"/>).  For any other drive the file lists, the file is refreshed first; a drive it
    /// doesn't list is asked about on its own.  The copy is kept for <c>Host:PeerDriveKeyCacheSeconds</c>
    /// (docs/drive-public-keys-plan.md).
    /// </para>
    /// </remarks>
    public async Task<DrivePublicKeyResponse> GetRemoteDriveWriteOnlyPublicKeyAsync(OdinId odinId, OdinSlug appSlug,
        OdinSlug driveSlug, IOdinContext odinContext, bool fresh = false)
    {
        // Either transit permission: fetching a public key reads it, and puts nothing on the peer's drive (a deposit
        // sealed to it still needs Write there when it arrives)
        AssertEitherTransitKey("Fetching a peer drive public key", odinContext);

        OdinSlug.Required(appSlug, nameof(appSlug));
        OdinSlug.Required(driveSlug, nameof(driveSlug));

        // v3: the answer carries CallerMayWrite; a copy cached before it would read as false
        var cacheKey = $"peer-drive-key-v3:{odinId}:{appSlug}:{driveSlug}";
        if (fresh)
        {
            // Past the cache, not through it: a lookup already under way for the same key would answer this one too
            await ForgetDriveKeysAsync(odinId);
            var answer = await LookUpDriveKeyAsync(odinId, appSlug, driveSlug, odinContext, fresh: true);
            if (IsCorrectedBySend(answer))
            {
                await cache.SetAsync(cacheKey, answer, odinConfiguration.Host.PeerDriveKeyCacheAge, tags: [DriveKeysTag(odinId)]);
            }

            return answer;
        }

        return await cache.GetOrSetAsync(cacheKey,
            _ => LookUpDriveKeyAsync(odinId, appSlug, driveSlug, odinContext, fresh: false),
            odinConfiguration.Host.PeerDriveKeyCacheAge, _ => EntrySize.Small, tags: [DriveKeysTag(odinId)],
            storeIf: IsCorrectedBySend);
    }

    /// <summary>
    /// After <paramref name="recipient"/> refused a send: sealed to a key the drive doesn't hold (93), or for access (40,
    /// the keys file may still say the caller may write).  Forgets this identity's copies of its drive keys and asks it
    /// for its keys again with the outbox item's <paramref name="token"/>.
    /// </summary>
    public async Task RenewDriveKeysAfterRefusalAsync(ApiResponse<PeerTransferResponse> response, OdinId recipient,
        ClientAuthenticationToken token, IOdinContext odinContext)
    {
        var errorCode = response.ErrorCode();
        if (errorCode == OdinClientErrorCode.SealedToUnknownKey || response.StatusCode == HttpStatusCode.Forbidden)
        {
            logger.LogInformation("ContactKeys: {recipient} refused a send ({status}, {code}); forgetting its drive keys " +
                                  "and refreshing its keys file", recipient, (int)response.StatusCode, errorCode);
            await ForgetDriveKeysAsync(recipient);
            await contactKeysService.TryRefreshAsync(recipient, odinContext, token);
        }
    }

    /// <summary>
    /// Whether a send would correct <paramref name="key"/> if it changed: a zero-knowledge drive the caller may write,
    /// whose next deposit is refused (93 or 40) once its key or the caller's access changes, and the refusal renews it
    /// (<see cref="RenewDriveKeysAfterRefusalAsync"/>).  No send is made on any other answer, so nothing would.
    /// </summary>
    private static bool IsCorrectedBySend(DrivePublicKeyResponse key) => key.IsZeroKnowledge && key.CallerMayWrite;

    private async Task<DrivePublicKeyResponse> LookUpDriveKeyAsync(OdinId odinId, OdinSlug appSlug, OdinSlug driveSlug,
        IOdinContext odinContext, bool fresh)
    {
        // A YouAuth caller asks as the public does (CreateClientAsync), so it doesn't get the connection's answer
        if (odinContext.AuthContext != "youauth-token")
        {
            // The file lists only drives the caller may write to, so a drive it doesn't list is asked about on its own:
            // refreshing the whole file wouldn't bring it.  One it lists is used as it is when a send would correct it,
            // and otherwise (or for a fresh answer) the whole file is refreshed first.
            var keys = await contactKeysService.GetConnectedAsync(odinId, odinContext,
                usable: stored => DriveKeyFrom(stored, appSlug, driveSlug) is not { } listed ||
                                  (!fresh && listed.PublicKeyCrc32 != 0 && IsCorrectedBySend(listed)));
            if (keys != null && DriveKeyFrom(keys, appSlug, driveSlug) is { } fromFile)
            {
                logger.LogInformation("ContactKeys: the key of {odinId}'s drive /apps/{app}/drives/{drive} came from the keys file",
                    odinId, appSlug, driveSlug);
                return fromFile;
            }
        }

        // Not connected, or a drive the keys file doesn't list (none by that address, or one the caller may not write)
        logger.LogInformation("ContactKeys: asking {odinId} for the key of its drive /apps/{app}/drives/{drive} on its own",
            odinId, appSlug, driveSlug);
        return await FetchRemoteDriveWriteOnlyPublicKeyAsync(odinId, appSlug, driveSlug, odinContext);
    }

    /// <summary>A keys file's live key for the drive, as this lookup answers</summary>
    private static DrivePublicKeyResponse DriveKeyFrom(StoredKeys keys, OdinSlug appSlug, OdinSlug driveSlug)
    {
        // One stored before keys were checked on arrival is treated as not listed
        if (StoredKey.DriveKey(keys, appSlug, driveSlug) is not { } stored || !stored.IsWellFormed())
        {
            return null;
        }

        return new DrivePublicKeyResponse
        {
            PublicKeyJwk = ZkSeal.PublicKeyJwk(stored.Key.FromBase64()),
            PublicKeyCrc32 = stored.PublicKeyCrc32 ?? 0,
            IsZeroKnowledge = stored.IsZeroKnowledge ?? false,
            SharingModel = stored.SharingModel ?? default,
            CallerMayWrite = stored.CallerMayWrite ?? false
        };
    }

    /// <summary>
    /// Forgets this identity's copies of <paramref name="odinId"/>'s drive public keys: one of its drives refused a
    /// deposit, or a check must not go by a copy.
    /// </summary>
    private async Task ForgetDriveKeysAsync(OdinId odinId) => await cache.RemoveByTagAsync(DriveKeysTag(odinId));

    private static string DriveKeysTag(OdinId odinId) => $"peer-drive-keys:{odinId}";

    private async Task<DrivePublicKeyResponse> FetchRemoteDriveWriteOnlyPublicKeyAsync(OdinId odinId, OdinSlug appSlug,
        OdinSlug driveSlug, IOdinContext odinContext)
    {
        var (_, httpClient) = await CreateClientAsync(odinId, null, odinContext);

        var request = new ResolveDriveAddressRequest
        {
            AppSlug = appSlug,
            DriveSlug = driveSlug
        };

        ApiResponse<DrivePublicKeyResponse> response = null;
        try
        {
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () => { response = await httpClient.GetDriveWriteOnlyPublicKey(request); });
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }

        if (response?.StatusCode == HttpStatusCode.NotFound)
        {
            throw new OdinClientException($"{odinId} has no drive at /apps/{appSlug}/drives/{driveSlug}",
                OdinClientErrorCode.InvalidDrive);
        }

        await HandleInvalidResponseAsync(odinId, response, odinContext);

        var key = response.Content;
        if (key == null || string.IsNullOrWhiteSpace(key.PublicKeyJwk))
        {
            throw new OdinSystemException(
                $"{odinId} returned no public key for /apps/{appSlug}/drives/{driveSlug}");
        }

        return key;
    }

    public async Task<QueryModifiedResult> GetModifiedAsync(OdinId odinId, QueryModifiedRequest request, FileSystemType fileSystemType,
        IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);

        try
        {
            var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);
            ApiResponse<QueryModifiedResponse> queryModifiedResponse = null;

            await Benchmark.MillisecondsAsync(logger, "QueryModified", async () =>
            {
                await TryRetry.Create()
                    .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                    .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                    .WithLogging(logger)
                    .ExecuteAsync(async () => { queryModifiedResponse = await httpClient.QueryModified(request); });
            });

            await HandleInvalidResponseAsync(odinId, queryModifiedResponse, odinContext);

            var response = queryModifiedResponse.Content;

            return new QueryModifiedResult()
            {
                SearchResults = TransformSharedSecret(response.SearchResults, icr, odinContext),
                Cursor = response.Cursor,
                IncludeHeaderContent = response.IncludeHeaderContent
            };
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
        finally
        {
            logger.LogDebug("Exiting GetModifiedAsync");
        }
    }

    public async Task<QueryBatchCollectionResponse> GetBatchCollectionAsync(OdinId odinId, QueryBatchCollectionRequest request,
        FileSystemType fileSystemType,
        IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);

        var (_, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);
        try
        {
            ApiResponse<QueryBatchCollectionResponse> queryBatchResponse = null;

            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () => { queryBatchResponse = await httpClient.QueryBatchCollection(request); });

            await HandleInvalidResponseAsync(odinId, queryBatchResponse, odinContext);

            var batch = queryBatchResponse.Content;
            foreach (var section in batch?.Results ?? [])
            {
                foreach (var header in section.SearchResults ?? [])
                {
                    WithoutVersionUpdatedUnlessV2(header, odinContext);
                }

                WithoutVersionUpdatedUnlessV2(section.FileRefs, odinContext);
            }

            return batch;
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
        finally
        {
            logger.LogDebug("Exiting GetBatchCollectionAsync");
        }
    }

    public async Task<QueryBatchResult> GetBatchAsync(OdinId odinId, QueryBatchRequest request, FileSystemType fileSystemType,
        IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);
        var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);

        try
        {
            ApiResponse<QueryBatchResponse> queryBatchResponse = null;

            await Benchmark.MillisecondsAsync(logger, "QueryBatch", async () =>
            {
                await TryRetry.Create()
                    .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                    .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                    .WithLogging(logger)
                    .ExecuteAsync(async () => { queryBatchResponse = await httpClient.QueryBatch(request); });
            });

            await Benchmark.MillisecondsAsync(logger, "HandleInvalidResponseAsync",
                async () => { await HandleInvalidResponseAsync(odinId, queryBatchResponse, odinContext); });

            return ToCallerResult(queryBatchResponse.Content, icr, odinContext);
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
        finally
        {
            logger.LogDebug("Exiting GetBatchAsync");
        }
    }

    public async Task<SharedSecretEncryptedFileHeader> GetFileHeaderAsync(OdinId odinId, ExternalFileIdentifier file,
        FileSystemType fileSystemType,
        IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);

        var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);

        try
        {
            ApiResponse<SharedSecretEncryptedFileHeader> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () => { response = await httpClient.GetFileHeader(file); });

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            await HandleInvalidResponseAsync(odinId, response, odinContext);

            var header = TransformSharedSecret(response.Content, icr, odinContext);
            return header;
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<(EncryptedKeyHeader encryptedKeyHeader, bool payloadIsEncrypted, PayloadStream payloadStream)> GetPayloadStreamAsync(
        OdinId odinId,
        ExternalFileIdentifier file, string key, FileChunk chunk, FileSystemType fileSystemType, IOdinContext odinContext)
    {
        var permissionContext = odinContext.PermissionsContext;
        permissionContext.AssertCanUsePeer(PeerAccess.Read);

        var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);
        try
        {
            ApiResponse<HttpContent> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () =>
                {
                    response = await httpClient.GetPayloadStream(new GetPayloadRequest() { File = file, Key = key, Chunk = chunk });
                });

            return await HandlePayloadResponseAsync(odinId, icr, key, response, odinContext);
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<(
        EncryptedKeyHeader ownerSharedSecretEncryptedKeyHeader,
        bool payloadIsEncrypted,
        string decryptedContentType,
        UnixTimeUtc? lastModified,
        Stream thumbnail)> GetThumbnailAsync(OdinId odinId, ExternalFileIdentifier file, int width, int height, string payloadKey,
        FileSystemType fileSystemType,
        IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);

        var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);
        try
        {
            ApiResponse<HttpContent> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () =>
                {
                    response = await httpClient.GetThumbnailStream(new GetThumbnailRequest()
                    {
                        File = file,
                        Width = width,
                        Height = height,
                        PayloadKey = payloadKey
                    });
                });

            return await HandleThumbnailResponseAsync(odinId, icr, response, odinContext);
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    // =====================================================================================
    // Temporal (time-boxed) read API — calls the remote peer's temporal endpoints, which assert
    // DrivePermission.ConditionalTemporalRead and clamp results to a recent window.
    // =====================================================================================

    public async Task<TemporalAccessStatus> VerifyTemporalAccessAsync(OdinId odinId, TargetDrive targetDrive,
        FileSystemType fileSystemType, IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);

        var (_, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);
        try
        {
            ApiResponse<TemporalAccessStatus> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () => { response = await httpClient.VerifyTemporalAccess(targetDrive); });

            await HandleInvalidResponseAsync(odinId, response, odinContext);
            return response.Content;
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<QueryBatchResult> GetTemporalBatchAsync(OdinId odinId, QueryBatchRequest request, FileSystemType fileSystemType,
        IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);
        var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);

        try
        {
            ApiResponse<QueryBatchResponse> queryBatchResponse = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .WithLogging(logger)
                .ExecuteAsync(async () => { queryBatchResponse = await httpClient.TemporalQueryBatch(request); });

            await HandleInvalidResponseAsync(odinId, queryBatchResponse, odinContext);

            return ToCallerResult(queryBatchResponse.Content, icr, odinContext);
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<SharedSecretEncryptedFileHeader> GetTemporalFileHeaderAsync(OdinId odinId, ExternalFileIdentifier file,
        FileSystemType fileSystemType, IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);
        var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);

        try
        {
            ApiResponse<SharedSecretEncryptedFileHeader> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () => { response = await httpClient.TemporalGetFileHeader(file); });

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            await HandleInvalidResponseAsync(odinId, response, odinContext);
            return TransformSharedSecret(response.Content, icr, odinContext);
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<(EncryptedKeyHeader encryptedKeyHeader, bool payloadIsEncrypted, PayloadStream payloadStream)>
        GetTemporalPayloadStreamAsync(OdinId odinId, ExternalFileIdentifier file, string key, FileChunk chunk,
            FileSystemType fileSystemType, IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);
        var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);

        try
        {
            ApiResponse<HttpContent> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () =>
                {
                    response = await httpClient.TemporalGetPayloadStream(new GetPayloadRequest { File = file, Key = key, Chunk = chunk });
                });

            return await HandlePayloadResponseAsync(odinId, icr, key, response, odinContext);
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<(
        EncryptedKeyHeader ownerSharedSecretEncryptedKeyHeader,
        bool payloadIsEncrypted,
        string decryptedContentType,
        UnixTimeUtc? lastModified,
        Stream thumbnail)> GetTemporalThumbnailAsync(OdinId odinId, ExternalFileIdentifier file, int width, int height, string payloadKey,
        FileSystemType fileSystemType, IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);
        var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);

        try
        {
            ApiResponse<HttpContent> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () =>
                {
                    response = await httpClient.TemporalGetThumbnailStream(new GetThumbnailRequest
                    {
                        File = file,
                        Width = width,
                        Height = height,
                        PayloadKey = payloadKey
                    });
                });

            return await HandleThumbnailResponseAsync(odinId, icr, response, odinContext);
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<IEnumerable<PerimeterDriveData>> GetDrivesByTypeAsync(OdinId odinId, Guid driveType, FileSystemType fileSystemType,
        IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);

        var (_, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);

        try
        {
            ApiResponse<IEnumerable<PerimeterDriveData>> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () =>
                {
                    response = await httpClient.GetDrives(new GetDrivesByTypeRequest()
                    {
                        DriveType = driveType
                    });
                });

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            await HandleInvalidResponseAsync(odinId, response, odinContext);
            return response.Content;
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<SharedSecretEncryptedFileHeader> GetFileHeaderByGlobalTransitIdAsync(OdinId odinId,
        GlobalTransitIdFileIdentifier file,
        FileSystemType fileSystemType, IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);

        var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);

        try
        {
            ApiResponse<SharedSecretEncryptedFileHeader> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () => { response = await httpClient.GetFileHeaderByGlobalTransitId(file); });

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            await HandleInvalidResponseAsync(odinId, response, odinContext);

            var header = TransformSharedSecret(response.Content, icr, odinContext);
            return header;
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<SharedSecretEncryptedFileHeader> GetFileHeaderByUniqueIdAsync(OdinId odinId, GetPayloadByUniqueIdRequest file,
        FileSystemType fileSystemType, IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);

        var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);

        try
        {
            ApiResponse<SharedSecretEncryptedFileHeader> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () => { response = await httpClient.GetFileHeaderByUniqueId(file); });

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            await HandleInvalidResponseAsync(odinId, response, odinContext);

            var header = TransformSharedSecret(response.Content, icr, odinContext);
            return header;
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<(EncryptedKeyHeader encryptedKeyHeader, bool payloadIsEncrypted, PayloadStream payloadStream)>
        GetPayloadByGlobalTransitIdAsync(OdinId odinId,
            GlobalTransitIdFileIdentifier file, string key,
            FileChunk chunk, FileSystemType fileSystemType, IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);

        var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);
        try
        {
            ApiResponse<HttpContent> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () =>
                {
                    response = await httpClient.GetPayloadStreamByGlobalTransitId(new GetPayloadByGlobalTransitIdRequest()
                    {
                        File = file,
                        Key = key,
                        Chunk = chunk
                    });
                });

            return await HandlePayloadResponseAsync(odinId, icr, key, response, odinContext);
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<(
            EncryptedKeyHeader ownerSharedSecretEncryptedKeyHeader,
            bool payloadIsEncrypted,
            string decryptedContentType,
            UnixTimeUtc? lastModified,
            Stream thumbnail)>
        GetThumbnailByGlobalTransitIdAsync(OdinId odinId, GlobalTransitIdFileIdentifier file, string payloadKey,
            int width, int height, bool directMatchOnly, FileSystemType fileSystemType, IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);

        var (icr, httpClient) = await CreateClientAsync(odinId, fileSystemType, odinContext);
        try
        {
            ApiResponse<HttpContent> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () =>
                {
                    response = await httpClient.GetThumbnailStreamByGlobalTransitId(new GetThumbnailByGlobalTransitIdRequest()
                    {
                        File = file,
                        PayloadKey = payloadKey,
                        Width = width,
                        Height = height,
                        DirectMatchOnly = directMatchOnly
                    });
                });

            return await HandleThumbnailResponseAsync(odinId, icr, response, odinContext);
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<RedactedOdinContext> GetRemoteDotYouContextAsync(OdinId odinId, IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);
        try
        {
            var (_, httpClient) = await CreateClientAsync(odinId, null, odinContext);

            ApiResponse<RedactedOdinContext> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () => { response = await httpClient.GetRemoteDotYouContext(); });

            await HandleInvalidResponseAsync(odinId, response, odinContext);

            return response.Content;
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<FileExistsOnPeerResponse> FileExistsOnRemoteByUniqueId(OdinId odinId, Guid driveId, Guid uniqueId,
        IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);
        try
        {
            var (_, httpClient) = await CreateClientAsync(odinId, null, odinContext);

            var remoteRequest = new RemoteFileExistsByUniqueIdRequest
            {
                DriveId = driveId,
                UniqueId = uniqueId,
            };

            ApiResponse<FileExistsOnPeerResponse> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () => { response = await httpClient.RemoteFileExistsByUniqueId(remoteRequest); });

            await HandleInvalidResponseAsync(odinId, response, odinContext);
            return response.Content;
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    public async Task<FileExistsOnPeerResponse> FileExistsOnRemoteByGlobalTransitId(OdinId odinId, Guid driveId, Guid globalTransitId,
        IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Read);
        try
        {
            var (_, httpClient) = await CreateClientAsync(odinId, null, odinContext);

            var remoteRequest = new RemoteFileExistsByGlobalTransitIdRequest
            {
                DriveId = driveId,
                GlobalTransitId = globalTransitId,
            };

            ApiResponse<FileExistsOnPeerResponse> response = null;
            await TryRetry.Create()
                .WithAttempts(odinConfiguration.Host.PeerOperationMaxAttempts)
                .WithDelay(odinConfiguration.Host.PeerOperationDelayMs)
                .ExecuteAsync(async () => { response = await httpClient.RemoteFileExistsByGlobalTransitId(remoteRequest); });

            await HandleInvalidResponseAsync(odinId, response, odinContext);
            return response.Content;
        }
        catch (TryRetryException t)
        {
            HandleTryRetryException(t, odinId);
            throw;
        }
    }

    private static void AssertEitherTransitKey(string what, IOdinContext odinContext)
    {
        var perms = odinContext.PermissionsContext;
        if (!perms.HasPermission(PermissionKeys.UseTransitRead) && !perms.HasPermission(PermissionKeys.UseTransitWrite))
        {
            throw PermissionContext.MissingPermissionKey(
                $"{what} requires {nameof(PermissionKeys.UseTransitRead)} or {nameof(PermissionKeys.UseTransitWrite)}",
                PermissionKeys.UseTransitWrite, PermissionKeys.UseTransitRead);
        }
    }

    private async Task<(IdentityConnectionRegistration, IPeerDriveQueryHttpClient)> CreateClientAsync(OdinId odinId,
        FileSystemType? fileSystemType,
        IOdinContext odinContext)
    {
        //TODO: this check is duplicated in the ResolveClientAccessToken method; need to centralize
        odinContext.PermissionsContext.AssertHasAtLeastOnePermission(
            PermissionKeys.UseTransitWrite,
            PermissionKeys.UseTransitRead);

        if (odinContext.AuthContext == "youauth-token")
        {
            //Youauth cannot 
            var authHttpClient = await odinHttpClientFactory.CreateClientAsync<IPeerDriveQueryHttpClient>(odinId, fileSystemType);
            return (null, authHttpClient);
        }

        //Note here we override the permission check because we have either UseTransitWrite or UseTransitRead
        var icr = await circleNetworkService.GetIcrAsync(odinId, odinContext, overrideHack: true, tryUpgradeEncryption: true);
        var authToken = icr.IsConnected() ? icr.CreateClientAuthToken(odinContext.PermissionsContext.GetIcrKey()) : null;
        var httpClient =
            await odinHttpClientFactory.CreateClientUsingAccessTokenAsync<IPeerDriveQueryHttpClient>(odinId, authToken, fileSystemType);
        return (icr, httpClient);
    }

    /// <summary>
    /// The remote's query-batch answer as this caller's result: headers get their key headers re-encrypted for the
    /// caller; file refs carry no key material and pass through as they are
    /// </summary>
    private QueryBatchResult ToCallerResult(QueryBatchResponse batch, IdentityConnectionRegistration icr, IOdinContext odinContext)
    {
        return new QueryBatchResult
        {
            QueryTime = batch.QueryTime,
            SearchResults = batch.SearchResults == null ? null : TransformSharedSecret(batch.SearchResults, icr, odinContext),
            FileRefs = WithoutVersionUpdatedUnlessV2(batch.FileRefs, odinContext),
            Cursor = new QueryBatchCursor(batch.CursorState),
            IncludeMetadataHeader = batch.IncludeMetadataHeader,
            HasMoreRows = batch.HasMoreRows
        };
    }

    /// <summary>
    /// The peer's file refs, without the version times it answers this server when this server's own caller isn't
    /// answered them (<see cref="DriveFileUtility.AnswersVersionUpdated"/>)
    /// </summary>
    /// <summary>
    /// The peer's header, without the version time it answers this server when this server's own caller isn't answered it
    /// </summary>
    private static void WithoutVersionUpdatedUnlessV2(SharedSecretEncryptedFileHeader header, IOdinContext odinContext)
    {
        if (header?.FileMetadata != null && !DriveFileUtility.AnswersVersionUpdated(odinContext))
        {
            header.FileMetadata.VersionUpdated = null;
        }
    }

    private static IEnumerable<FileRef> WithoutVersionUpdatedUnlessV2(IEnumerable<FileRef> fileRefs, IOdinContext odinContext)
    {
        if (fileRefs != null && !DriveFileUtility.AnswersVersionUpdated(odinContext))
        {
            foreach (var fileRef in fileRefs)
            {
                fileRef.VersionUpdated = null;
            }
        }

        return fileRefs;
    }

    private List<SharedSecretEncryptedFileHeader> TransformSharedSecret(IEnumerable<SharedSecretEncryptedFileHeader> headers,
        IdentityConnectionRegistration icr, IOdinContext odinContext)
    {
        var result = new List<SharedSecretEncryptedFileHeader>();
        foreach (var clientFileHeader in headers)
        {
            result.Add(TransformSharedSecret(clientFileHeader, icr, odinContext));
        }

        return result;
    }

    /// <summary>
    /// Converts the icr-shared-secret-encrypted key header to an owner-shared-secret encrypted key header
    /// </summary>
    private SharedSecretEncryptedFileHeader TransformSharedSecret(SharedSecretEncryptedFileHeader sharedSecretEncryptedFileHeader,
        IdentityConnectionRegistration icr, IOdinContext odinContext)
    {
        WithoutVersionUpdatedUnlessV2(sharedSecretEncryptedFileHeader, odinContext);
        if (odinContext.AuthContext == "youauth-token")
        {
            sharedSecretEncryptedFileHeader.SharedSecretEncryptedKeyHeader = EncryptedKeyHeader.Empty();
            return sharedSecretEncryptedFileHeader;
        }

        EncryptedKeyHeader ownerSharedSecretEncryptedKeyHeader;
        if (sharedSecretEncryptedFileHeader.FileMetadata.IsEncrypted)
        {
            var currentKey = icr.CreateClientAccessToken(odinContext.PermissionsContext.GetIcrKey()).SharedSecret;
            var icrEncryptedKeyHeader = sharedSecretEncryptedFileHeader.SharedSecretEncryptedKeyHeader;
            ownerSharedSecretEncryptedKeyHeader = ReEncrypt(currentKey, icrEncryptedKeyHeader, odinContext);
        }
        else
        {
            ownerSharedSecretEncryptedKeyHeader = EncryptedKeyHeader.Empty();
        }

        sharedSecretEncryptedFileHeader.SharedSecretEncryptedKeyHeader = ownerSharedSecretEncryptedKeyHeader;

        return sharedSecretEncryptedFileHeader;
    }

    /// <summary>
    /// A payload's or thumbnail's key header from the peer's answer, for the caller: empty for an unencrypted one, none
    /// for a client-locked file's (the client opens it with the file key and its IV), else re-locked for the caller.
    /// </summary>
    private EncryptedKeyHeader PayloadKeyHeaderFrom(ApiResponse<HttpContent> response, bool payloadIsEncrypted,
        IdentityConnectionRegistration icr, IOdinContext odinContext)
    {
        if (!payloadIsEncrypted)
        {
            return EncryptedKeyHeader.Empty();
        }

        if (!response.Headers.TryGetValues(HttpHeaderConstants.IcrEncryptedSharedSecret64Header, out var ssHeaders))
        {
            return null;
        }

        return ReEncrypt(icr.CreateClientAccessToken(odinContext.PermissionsContext.GetIcrKey()).SharedSecret,
            EncryptedKeyHeader.FromBase64(ssHeaders.Single()), odinContext);
    }

    private EncryptedKeyHeader ReEncrypt(SensitiveByteArray currentKey, EncryptedKeyHeader encryptedKeyHeader, IOdinContext odinContext)
    {
        if (encryptedKeyHeader.IsOpaqueToServer())
        {
            // A client-locked key header comes from the peer as stored: only a device holding that drive's keys
            // opens it; a share's comes locked with the member's circle key (Private Share).  A peer shows one only
            // to a caller its read rule admits; passed on rather than failing the whole read
            return encryptedKeyHeader;
        }

        var newKey = odinContext.PermissionsContext.SharedSecretKey;
        var keyHeader = encryptedKeyHeader.DecryptAesToKeyHeader(ref currentKey);

        var newEncryptedKeyHeader = EncryptedKeyHeader.EncryptKeyHeaderAes(keyHeader, keyHeader.Iv, ref newKey);
        keyHeader.AesKey.Wipe();

        return newEncryptedKeyHeader;
    }

    // The peer's payload or thumbnail will not arrive (#1913): passed on as the same 410, not an unhandled error
    private static void AssertPayloadNotGone(OdinId odinId, ApiResponse<HttpContent> response)
    {
        if (response.StatusCode == HttpStatusCode.Gone)
        {
            throw new OdinPayloadGoneException($"The payload is not available at [{odinId}]", null);
        }
    }

    // The peer's file is deleted: passed on as the same 404 with its code, not as a file that isn't there
    private static void AssertNotDeletedAt(OdinId odinId, ApiResponse<HttpContent> response)
    {
        if (response.ErrorCode() == OdinClientErrorCode.FileDeleted)
        {
            throw new OdinFileDeletedException($"The file is deleted at [{odinId}]");
        }
    }

    private async Task HandleInvalidResponseAsync<T>(OdinId odinId, ApiResponse<T> response, IOdinContext odinContext)
    {
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            if (response.Headers.TryGetValues(HttpHeaderConstants.RemoteServerIcrIssue, out var values))
            {
                var icrIssueHeaderExists = bool.TryParse(values.SingleOrDefault() ?? bool.FalseString, out var isIcrIssue);
                if (icrIssueHeaderExists && isIcrIssue)
                {
                    await circleNetworkService.RevokeConnectionAsync(odinId, odinContext);
                }
            }

            throw new OdinSecurityException("Remote server returned 403");
        }

        if (response.StatusCode == HttpStatusCode.InternalServerError)
        {
            throw new OdinClientException("Remote server returned 500", OdinClientErrorCode.RemoteServerReturnedInternalServerError);
        }

        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            throw new OdinClientException("Remote server returned 503", OdinClientErrorCode.RemoteServerReturnedUnavailable);
        }

        if (response.IsSuccessStatusCode)
        {
            //the server might not be an odin server
            var isOdinServer = response.Headers.TryGetValues(OdinHeaderNames.OdinVersionTag, out _);
            if (!isOdinServer)
            {
                throw new OdinClientException("Peer server is not an ODIN server", OdinClientErrorCode.RemoteServerIsNotAnOdinServer);
            }
        }

        if (!response.IsSuccessStatusCode || response.Content == null)
        {
            logger.LogWarning("Unhandled peer error response from [{odinId}]: {response.StatusCode}", odinId, response.StatusCode);
            throw new OdinClientException($"Unhandled peer error response from [{odinId}]: {response.StatusCode}");
        }
    }


    private async Task<(
            EncryptedKeyHeader ownerSharedSecretEncryptedKeyHeader,
            bool payloadIsEncrypted,
            string decryptedContentType,
            UnixTimeUtc? lastModified,
            Stream thumbnail)>
        HandleThumbnailResponseAsync(OdinId odinId, IdentityConnectionRegistration icr, ApiResponse<HttpContent> response,
            IOdinContext odinContext)
    {
        // The response is ours until its body stream is handed back. On any other way out dispose it, or the
        // connection stays checked out of the pool until the GC finds it.
        try
        {
            return await ParseThumbnailResponseAsync(odinId, icr, response, odinContext);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<(
            EncryptedKeyHeader ownerSharedSecretEncryptedKeyHeader,
            bool payloadIsEncrypted,
            string decryptedContentType,
            UnixTimeUtc? lastModified,
            Stream thumbnail)>
        ParseThumbnailResponseAsync(OdinId odinId, IdentityConnectionRegistration icr, ApiResponse<HttpContent> response,
            IOdinContext odinContext)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            AssertNotDeletedAt(odinId, response);
            response.Dispose();
            return (null, default, null, null, Stream.Null);
        }

        AssertPayloadNotGone(odinId, response);
        await HandleInvalidResponseAsync(odinId, response, odinContext);

        var decryptedContentType = response.Headers.GetValues(HttpHeaderConstants.DecryptedContentType).Single();
        var payloadIsEncrypted = bool.Parse(response.Headers.GetValues(HttpHeaderConstants.PayloadEncrypted).Single());

        if (!DriveFileUtility.TryParseLastModifiedHeader(response.ContentHeaders, out var lastModified))
        {
            logger.LogDebug($"Could not parse remote server response last modified for thumbnail");
        }

        var sharedSecretEncryptedKeyHeader = PayloadKeyHeaderFrom(response, payloadIsEncrypted, icr, odinContext);

        var stream = await response!.Content!.ReadAsStreamAsync();

        return (sharedSecretEncryptedKeyHeader, payloadIsEncrypted, decryptedContentType, lastModified, stream);
    }


    private async Task<(EncryptedKeyHeader encryptedKeyHeader, bool payloadIsEncrypted, PayloadStream payloadStream)>
        HandlePayloadResponseAsync(
            OdinId odinId, IdentityConnectionRegistration icr, string key, ApiResponse<HttpContent> response, IOdinContext odinContext)
    {
        // The response is ours until its body stream is handed back. On any other way out dispose it, or the
        // connection stays checked out of the pool until the GC finds it.
        try
        {
            return await ParsePayloadResponseAsync(odinId, icr, key, response, odinContext);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<(EncryptedKeyHeader encryptedKeyHeader, bool payloadIsEncrypted, PayloadStream payloadStream)>
        ParsePayloadResponseAsync(
            OdinId odinId, IdentityConnectionRegistration icr, string key, ApiResponse<HttpContent> response, IOdinContext odinContext)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            AssertNotDeletedAt(odinId, response);
            response.Dispose();
            return (null, default, null);
        }

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            throw new OdinRangeNotSatisfiableException(response.ContentHeaders?.ContentRange?.Length,
                $"The range is not satisfiable at [{odinId}]");
        }

        AssertPayloadNotGone(odinId, response);
        await HandleInvalidResponseAsync(odinId, response, odinContext);

        var decryptedContentType = response.Headers.GetValues(HttpHeaderConstants.DecryptedContentType).Single();
        var payloadIsEncrypted = bool.Parse(response.Headers.GetValues(HttpHeaderConstants.PayloadEncrypted).Single());

        if (!DriveFileUtility.TryParseLastModifiedHeader(response.ContentHeaders, out var lastModified))
        {
            logger.LogInformation($"Could not parse last modified for payload (key:{key})");
        }

        var ownerSharedSecretEncryptedKeyHeader = PayloadKeyHeaderFrom(response, payloadIsEncrypted, icr, odinContext);

        var contentLength = response.Content?.Headers.ContentLength ?? throw new OdinSystemException("Missing Content-Length header");

        var stream = await response.Content!.ReadAsStreamAsync();
        var remoteRange = response.Content.Headers.ContentRange;
        var payloadStream = new PayloadStream(key, decryptedContentType, contentLength, lastModified.GetValueOrDefault(UnixTimeUtc.Now()),
            stream)
        {
            ContentRange = remoteRange is { From: not null, To: not null } ? remoteRange : null
        };
        return (ownerSharedSecretEncryptedKeyHeader, payloadIsEncrypted, payloadStream);
    }

    private void HandleTryRetryException(TryRetryException ex, OdinId odinId)
    {
        var e = ex.InnerException;
        if (e is HttpRequestException or OperationCanceledException)
        {
            throw new OdinClientException($"Failed while calling remote identity ({odinId})", e);
        }
    }
}