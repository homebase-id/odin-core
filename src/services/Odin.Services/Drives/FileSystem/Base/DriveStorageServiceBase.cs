using MediatR;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Storage.Cache;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Time;
using Odin.Services.Apps;
using Odin.Services.Authorization.Acl;
using Odin.Services.Base;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Ttl;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Drives.Management;
using Odin.Services.Drives.Shares;
using Odin.Services.Mediator;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Incoming.Drive.Transfer;
using Odin.Services.Util;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Odin.Services.Authorization.ExchangeGrants;

using Odin.Services.Registry.PayloadMove;
using Odin.Services.Apps.Platform;

namespace Odin.Services.Drives.FileSystem.Base
{
    public abstract class DriveStorageServiceBase(
        ILogger<DriveStorageServiceBase> logger,
        IMediator mediator,
        IDriveAclAuthorizationService driveAclAuthorizationService,
        IDriveManager driveManager,
        LongTermStorageManager longTermStorageManager,
        UploadStorageManager uploadStorageManager,
        InboxStorageManager inboxStorageManager,
        IdentityDatabase db,
        InboxFileStore inboxFileStore,
        UploadFileStore uploadFileStore,
        FileExpiryScheduler fileExpiryScheduler,
        PayloadMoveArrivals payloadMoveArrivals) : RequirePermissionsBase
    {
        private readonly ILogger<DriveStorageServiceBase> _logger = logger;

        protected override IDriveManager DriveManager { get; } = driveManager;

        private IDriveFileStore ResolveStore(StagingArea area) => area switch
        {
            StagingArea.Upload => uploadFileStore,
            StagingArea.Inbox  => inboxFileStore, // TODO:INBOX drop this arm with the folder-based inbox
            _ => throw new ArgumentOutOfRangeException(nameof(area))
        };

        private static string StagingRoot(StagingArea area, StorageDrive drive) => area switch
        {
            StagingArea.Upload => drive.GetDriveUploadPath(),
            StagingArea.Inbox  => drive.GetDriveInboxPath(), // TODO:INBOX drop this arm with the folder-based inbox
            _ => throw new ArgumentOutOfRangeException(nameof(area))
        };

        /// <summary>
        /// Gets the <see cref="FileSystemType"/> of which the inheriting class manages
        /// </summary>
        public abstract FileSystemType GetFileSystemType();

        public async Task<SharedSecretEncryptedFileHeader> GetSharedSecretEncryptedHeader(InternalDriveFileId file,
            IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanReadDriveAsync(file.DriveId, odinContext);
            var (serverFileHeader, shared, drive) = await ReadForCallerAsync(file, odinContext);
            if (serverFileHeader == null)
            {
                return null;
            }

            AssertValidFileSystemType(serverFileHeader.ServerMetadata);

            // A member reading through a share gets that share's locked file key (section 6)
            return DriveFileUtility.CreateClientFileHeader(serverFileHeader, drive, odinContext, callerShares: shared?.LiveRowsOf(file.FileId));
        }

        /// <summary>
        /// Gets an EncryptedKeyHeader for a given payload using the payload's IV.  A deleted file's payload is answered as
        /// such (<see cref="AssertNotDeletedForPayloads"/>); every caller is a read a request asked for.
        /// </summary>
        public async Task<(ServerFileHeader header, PayloadDescriptor payloadDescriptor, EncryptedKeyHeader encryptedKeyHeader, bool
                fileExists)>
            GetPayloadSharedSecretEncryptedKeyHeaderAsync(InternalDriveFileId file, string payloadKey, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            var serverFileHeader = await this.GetServerFileHeader(file, odinContext);
            if (serverFileHeader == null)
            {
                return (null, null, null, false);
            }

            var payloadDescriptor = serverFileHeader.FileMetadata.GetPayloadDescriptor(payloadKey);
            if (null == payloadDescriptor)
            {
                AssertNotDeletedForPayloads(serverFileHeader);
                return (null, null, null, false);
            }

            EncryptedKeyHeader payloadEncryptedKeyHeader = odinContext.Caller.ClientTokenType == ClientTokenType.Cdn
                ? null
                : DriveFileUtility.GetPayloadEncryptedKeyHeader(
                    serverFileHeader,
                    payloadDescriptor,
                    odinContext);

            return (serverFileHeader, payloadDescriptor, payloadEncryptedKeyHeader, true);
        }

        // =====================================================================================
        // Temporal (time-boxed) read API.
        //
        // These methods are the ONLY read path that honors DrivePermission.ConditionalTemporalRead.
        // They assert the temporal flag (NOT Read) and drop any file whose server-set modified date is
        // older than the resolved window cutoff. The normal read methods above intentionally reject the
        // temporal flag, so a caller holding only that flag can read exclusively through here.
        // =====================================================================================

        private async Task<ServerFileHeader> GetTemporalServerFileHeader(InternalDriveFileId file, IOdinContext odinContext) =>
            (await GetTemporalServerFileHeaderWithSharesAsync(file, odinContext)).header;

        /// <summary>The temporal read of a header, with the caller's shares on a Private Share drive (section 6), and its drive.</summary>
        private async Task<(ServerFileHeader header, CallerShares shares, StorageDrive drive)> GetTemporalServerFileHeaderWithSharesAsync(
            InternalDriveFileId file, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            odinContext.PermissionsContext.AssertCanConditionalTemporalReadDrive(file.DriveId);

            // ReadForCallerAsync enforces the per-file ACL.
            var (header, shares, drive) = await ReadForCallerAsync(file, odinContext);
            if (header == null)
            {
                return (null, null, drive);
            }

            AssertValidFileSystemType(header.ServerMetadata);

            // Time-window clamp on the server-set modified timestamp (FileMetadata.Updated). Out-of-window
            // files are reported as missing (null -> 404) with no distinguishable signal.
            var cutoff = TemporalReadPolicy.ResolveCutoff(odinContext, drive);
            if (cutoff != null && header.FileMetadata.Updated < cutoff.Value)
            {
                return (null, null, drive);
            }

            return (header, shares, drive);
        }

        public async Task<SharedSecretEncryptedFileHeader> GetTemporalSharedSecretEncryptedHeader(InternalDriveFileId file,
            IOdinContext odinContext)
        {
            var (serverFileHeader, shares, drive) = await GetTemporalServerFileHeaderWithSharesAsync(file, odinContext);
            if (serverFileHeader == null)
            {
                return null;
            }

            // A member reading through a share gets that share's locked file key, as by the regular read (section 6)
            return DriveFileUtility.CreateClientFileHeader(serverFileHeader, drive, odinContext, callerShares: shares?.LiveRowsOf(file.FileId));
        }

        public async Task<(ServerFileHeader header, PayloadDescriptor payloadDescriptor, EncryptedKeyHeader encryptedKeyHeader, bool
                fileExists)>
            GetTemporalPayloadSharedSecretEncryptedKeyHeaderAsync(InternalDriveFileId file, string payloadKey, IOdinContext odinContext)
        {
            var serverFileHeader = await this.GetTemporalServerFileHeader(file, odinContext);
            if (serverFileHeader == null)
            {
                return (null, null, null, false);
            }

            var payloadDescriptor = serverFileHeader.FileMetadata.GetPayloadDescriptor(payloadKey);
            if (null == payloadDescriptor)
            {
                return (null, null, null, false);
            }

            EncryptedKeyHeader payloadEncryptedKeyHeader = odinContext.Caller.ClientTokenType == ClientTokenType.Cdn
                ? null
                : DriveFileUtility.GetPayloadEncryptedKeyHeader(serverFileHeader, payloadDescriptor, odinContext);

            return (serverFileHeader, payloadDescriptor, payloadEncryptedKeyHeader, true);
        }

        public async Task<PayloadStream> GetTemporalPayloadStreamAsync(InternalDriveFileId file, string key, FileChunk chunk,
            IOdinContext odinContext)
        {
            TenantPathManager.AssertValidPayloadKey(key);

            // Asserts the temporal flag + applies the window clamp before any payload bytes are read.
            var header = await GetTemporalServerFileHeader(file, odinContext);
            if (header == null)
            {
                return null;
            }

            var descriptor = header.FileMetadata.GetPayloadDescriptor(key);
            if (descriptor == null)
            {
                return null;
            }

            // Every reader's range is resolved here, before anything is opened
            var range = chunk?.ResolveAgainst(descriptor.BytesWritten);

            var drive = await DriveManager.GetDriveAsync(file.DriveId);
            try
            {
                return await OpenPayloadStreamAsync(drive, file.FileId, descriptor, range);
            }
            catch (OdinFileHeaderHasCorruptPayloadException)
            {
                if (drive.TargetDriveInfo == FeedApp.FeedDrive)
                {
                    return null;
                }

                throw;
            }
        }

        public async Task<(Stream stream, ThumbnailDescriptor thumbnail)> GetTemporalThumbnailPayloadStreamAsync(
            InternalDriveFileId file, int width, int height, string payloadKey, UnixTimeUtcUnique payloadUid, IOdinContext odinContext,
            bool directMatchOnly = false)
        {
            TenantPathManager.AssertValidPayloadKey(payloadKey);

            var header = await GetTemporalServerFileHeader(file, odinContext);
            var thumbs = header?.FileMetadata.GetPayloadDescriptor(payloadKey)?.Thumbnails?.ToList();
            if (null == thumbs || !thumbs.Any())
            {
                return (Stream.Null, null);
            }

            var drive = await DriveManager.GetDriveAsync(file.DriveId);

            var directMatchingThumb = thumbs.SingleOrDefault(t => t.PixelHeight == height && t.PixelWidth == width);
            if (null != directMatchingThumb)
            {
                try
                {
                    var s = await longTermStorageManager.GetThumbnailStreamAsync(drive, file.FileId, width, height, payloadKey, payloadUid);
                    return (s, directMatchingThumb);
                }
                catch (Exception)
                {
                    if (drive.TargetDriveInfo == FeedApp.FeedDrive)
                    {
                        return (Stream.Null, directMatchingThumb);
                    }

                    throw;
                }
            }

            var nextSizeUp = DriveFileUtility.FindMatchingThumbnail(thumbs, width, height, directMatchOnly);
            if (null == nextSizeUp)
            {
                return (Stream.Null, null);
            }

            try
            {
                var stream = await longTermStorageManager.GetThumbnailStreamAsync(
                    drive, file.FileId, nextSizeUp.PixelWidth, nextSizeUp.PixelHeight, payloadKey, payloadUid);
                return (stream, nextSizeUp);
            }
            catch (Exception)
            {
                if (drive.TargetDriveInfo == FeedApp.FeedDrive)
                {
                    return (Stream.Null, nextSizeUp);
                }

                throw;
            }
        }

        public async Task<InternalDriveFileId> CreateInternalFileId(Guid driveId, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(driveId, odinContext);
            var df = new InternalDriveFileId()
            {
                FileId = longTermStorageManager.CreateFileId(),
                DriveId = driveId,
            };

            return df;
        }

        public async Task<(int originalRecipientCount, PagedResult<RecipientTransferHistoryItem> results)> GetTransferHistory(
            InternalDriveFileId file, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            var serverFileHeader = await this.GetServerFileHeader(file, odinContext);
            if (serverFileHeader == null)
            {
                return (0, null);
            }

            var results = await longTermStorageManager.GetTransferHistory(file.DriveId, file.FileId);

            var pagedResults = new PagedResult<RecipientTransferHistoryItem>(PageOptions.All, 1, results);
            return (serverFileHeader.ServerMetadata.OriginalRecipientCount, pagedResults);
        }

        private async Task UpdateActiveFileHeaderInternal(InternalDriveFileId targetFile, ServerFileHeader header,
            IOdinContext odinContext,
            bool raiseEvent, bool changedByPeer)
        {
            if (!header.IsValid())
            {
                throw new OdinSystemException(
                    "An invalid header was passed to the update header method.  You need more checks in place before getting here");
            }

            await AssertDriveIsNotArchived(targetFile.DriveId, odinContext);
            await AssertCanWriteToDrive(targetFile.DriveId, odinContext);

            var metadata = header.FileMetadata;

            //TODO: need to encrypt the metadata parts
            metadata.File = targetFile; //TBH it's strange having this but we need the metadata to have the file and drive embedded

            if (metadata.FileState != FileState.Active)
            {
                throw new OdinClientException("Cannot update non-active file", OdinClientErrorCode.CannotUpdateNonActiveFile);
            }

            // Every caller passes a header it read: a file gone since was hard-deleted (a purge, the expiry job) or has
            // expired, and writing the header as a new file would bring it back, payloads whose bytes are gone (#1963)
            var existingHeader = await this.GetServerFileHeaderInternal(targetFile, odinContext, confirmAMiss: true) ??
                                 throw new OdinClientException($"No such file {targetFile.FileId}", OdinClientErrorCode.FileNotFound);
            metadata.GlobalTransitId = existingHeader.FileMetadata.GlobalTransitId;
            metadata.FileState = existingHeader.FileMetadata.FileState;
            metadata.SenderOdinId = existingHeader.FileMetadata.SenderOdinId;
            metadata.OriginalAuthor = existingHeader.FileMetadata.OriginalAuthor;
            SetTransitUpdated(existingHeader.FileMetadata, metadata, changedByPeer);
            ApplyShortenOnlyTtl(existingHeader.FileMetadata, metadata);

            // WriteFileHeaderInternal sets the Created / Updated on header.FileMetadata
            await AssertPayloadsExistOnFileSystemAsync(header);
            await WriteFileHeaderInternal(header, odinContext);

            //HACKed in for Feed drive -> Should become a data subscription check
            if (raiseEvent)
            {
                await PublishFileChangedAsync(targetFile, header, odinContext);
            }
        }

        /// <summary>
        /// Writes a new file header w/o checking for an existing one
        /// </summary>
        public async Task WriteNewFileHeader(InternalDriveFileId targetFile, ServerFileHeader header, IOdinContext odinContext,
            bool raiseEvent = false, Guid? useThisVersionTag = null)
        {
            if (!header.IsValid())
            {
                throw new OdinSystemException(
                    "An invalid header was passed to the update header method.  You need more checks in place before getting here");
            }

            await AssertDriveIsNotArchived(targetFile.DriveId, odinContext);
            await AssertCanWriteToDrive(targetFile.DriveId, odinContext);

            var metadata = header.FileMetadata;

            //TODO: need to encrypt the metadata parts
            metadata.File = targetFile; //TBH it's strange having this but we need the metadata to have the file and drive embedded
            metadata.FileState = FileState.Active;
            metadata.TransitUpdated = 0; // a new file has not been changed over transit (FileMetadata.TransitUpdated)

            await WriteFileHeaderInternal(header, odinContext, useThisVersionTag, newFile: true); // sets the header.FileMetadata.Created/Updated

            //HACKed in for Feed drive -> should become data subscription
            if (raiseEvent)
            {
                if (await TryShouldRaiseDriveEventAsync(targetFile))
                {
                    await TryPublishAsync(new DriveFileAddedNotification
                    {
                        File = targetFile,
                        ServerFileHeader = header,
                        OdinContext = odinContext,
                    });
                }
            }
        }

        public async Task<Int64> WriteUploadStream(InternalDriveFileId file, string extension, Stream stream, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanWriteToDrive(file.DriveId, odinContext);
            return await uploadStorageManager.WriteUploadStream(file, extension, stream);
        }

        // TODO:INBOX No production callers remain: the peer-transfer path streams to long-term and the feed path
        // now carries metadata on the inbox row. Only InboxStorageManagerTests still exercises it. Delete together
        // with the folder-based inbox.
        public async Task<Int64> WriteInboxStream(InternalDriveFileId file, string extension, Stream stream, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanWriteToDrive(file.DriveId, odinContext);
            return await inboxStorageManager.WriteInboxStream(file, extension, stream);
        }

        /// <summary>
        /// Streams an incoming peer payload/thumbnail straight into long-term storage under the (incoming)
        /// <paramref name="file"/> fileId, bypassing the inbox staging folder. Used by the peer receive path so
        /// that inbox processing has nothing to copy at commit time (see <see cref="StagingArea.LongTerm"/>).
        /// <paramref name="extension"/> is the staging-style payload/thumbnail extension.
        /// </summary>
        public async Task<Int64> WritePayloadDirectlyToLongTerm(InternalDriveFileId file, string extension, Stream stream,
            IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanWriteToDrive(file.DriveId, odinContext);
            var drive = await DriveManager.GetDriveAsync(file.DriveId);
            return await longTermStorageManager.WriteStreamDirectToLongTermAsync(drive, file.FileId, extension, stream);
        }

        /// <summary>
        /// The drive's requirePayloadHashes rule, checked per payload before any of its bytes are read
        /// </summary>
        public async Task AssertPayloadHashPresentIfRequiredAsync(Guid driveId, string payloadKey, PayloadHash hash)
        {
            var drive = await DriveManager.GetDriveAsync(driveId, failIfInvalid: true);
            PayloadHash.AssertRequired(payloadKey, hash, drive.RequirePayloadHashes);
        }

        /// <summary>
        /// Writes one payload received from a peer, to the upload folder (<paramref name="directWrite"/>) or straight to
        /// long-term. When the sender's descriptor carries hashes (#1895) the stored hash is verified as the bytes stream
        /// in. A mismatch, or a payload refused part way (past the host's largest, which the callers' stream enforces),
        /// deletes what was written before rethrowing; the callers' own cleanup does not cover a payload that failed
        /// part way.
        /// </summary>
        public async Task WriteIncomingPeerPayload(InternalDriveFileId file, PayloadDescriptor descriptor, bool isEncrypted,
            bool directWrite, Stream data, IOdinContext odinContext)
        {
            await AssertPayloadHashPresentIfRequiredAsync(file.DriveId, descriptor.Key, descriptor.Hash);
            PayloadHash.AssertValid(descriptor.Key, descriptor.Hash, isEncrypted);

            var extension = TenantPathManager.GetBasePayloadFileNameAndExtension(descriptor.Key, descriptor.Uid);
            await using var hashing = descriptor.Hash?.Verifying(descriptor.Key, data);
            try
            {
                if (directWrite)
                {
                    await WriteUploadStream(file, extension, hashing ?? data, odinContext);
                }
                else
                {
                    await WritePayloadDirectlyToLongTerm(file, extension, hashing ?? data, odinContext);
                }

                if (hashing != null)
                {
                    descriptor.Hash.AssertStoredHashMatches(descriptor.Key, hashing);
                }
            }
            catch (Exception e) when ((e as OdinClientException ?? e.InnerException as OdinClientException) is { } refused)
            {
                // A store may wrap the refusal (S3FileStore does): it is still the sender's, a 400
                List<PayloadDescriptor> written = [new() { Key = descriptor.Key, Uid = descriptor.Uid }];
                if (directWrite)
                {
                    await CleanupUploadTemporaryFiles(file, written, odinContext);
                }
                else
                {
                    await CleanupAbandonedLongTermPayloads(file, written, odinContext);
                }

                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refused);
                throw;
            }
        }

        public async Task<bool> UploadFileExists(InternalDriveFileId file, string extension, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            odinContext.Caller.AssertCallerIsOwner();
            return await uploadStorageManager.UploadFileExists(file, extension);
        }

        // TODO:INBOX Backs the test-only owner endpoint over the folder-based inbox; delete once the folder is drained.
        public async Task<bool> InboxFileExists(InternalDriveFileId file, string extension, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            odinContext.Caller.AssertCallerIsOwner();
            return await inboxStorageManager.InboxFileExists(file, extension);
        }

        /// <summary>
        /// Tests if additional payload or thumbnail files for the given file
        /// </summary>
        public async Task<bool> HasOrphanPayloads(InternalDriveFileId file, IOdinContext odinContext)
        {
            odinContext.Caller.AssertCallerIsOwner();
            var originalHeader = await this.GetServerFileHeaderInternal(file, odinContext);
            var metadata = originalHeader.FileMetadata;
            // return await orphanTestUtil.HasOrphanPayloadsOrThumbnails(file, metadata.Payloads);
            return false;
        }

        /// <summary>
        /// Opens a staged file for reading; the caller disposes the stream.
        /// </summary>
        public async Task<Stream> OpenTempFileForReadingAsync(InternalDriveFileId file, string extension,
            StagingArea sourceArea, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanWriteToDrive(file.DriveId, odinContext);

            var drive = await DriveManager.GetDriveAsync(file.DriveId);
            var store = ResolveStore(sourceArea);
            var path = Path.Combine(StagingRoot(sourceArea, drive), TenantPathManager.GetFilename(file.FileId, extension));
            return await store.OpenReadAsync(path);
        }

        /// <summary>
        /// Why a payload or thumbnail read failed, asked in a fixed order: still arriving in a payload move
        /// (404, retry later), then replaced since the caller resolved it (see
        /// <see cref="AssertPayloadVersionHasNotMovedAsync"/>), then gone: the file is missing and nothing will
        /// bring it (<see cref="OdinPayloadGoneException"/>, 410, #1913). Returns quietly only for a read that
        /// failed with the file there; the caller rethrows.
        /// </summary>
        private async Task ExplainMissingPayloadAsync(
            InternalDriveFileId file,
            string payloadKey,
            UnixTimeUtcUnique resolvedUid,
            IOdinContext odinContext,
            Exception inner,
            PayloadDescriptor currentInHand = null)
        {
            var isMissing = inner is OdinFileHeaderHasCorruptPayloadException;
            if (isMissing)
            {
                await payloadMoveArrivals.AssertNotStillArrivingAsync();
            }

            await AssertPayloadVersionHasNotMovedAsync(file, payloadKey, resolvedUid, odinContext, inner, currentInHand);

            if (isMissing)
            {
                // Logged here, not as the 500 it used to be: a source that never had it, or a store that lost it
                _logger.LogWarning(inner, "Payload {payloadKey} on file {fileId} is named by its header but not in the store",
                    payloadKey, file.FileId);
                throw new OdinPayloadGoneException(
                    $"Payload '{payloadKey}' on file {file.FileId} is not available and will not be.", inner);
            }
        }

        /// <summary>
        /// Throws <see cref="OdinPayloadVersionGoneException"/> when the payload has been replaced since
        /// the caller resolved <paramref name="resolvedUid"/>; returns quietly when it has not.
        /// </summary>
        /// <remarks>
        /// A read is two steps and a writer can land between them, so the file a header named is gone
        /// while the file itself is fine -- a 500 tells the caller "the server broke" when the truth is
        /// "that version is gone", and a re-read gets them the new one.
        /// <para>
        /// Whether the version moved is the difference between "re-read the header" and "it is gone", so
        /// it is asked rather than assumed: if the current header still names the uid whose file is
        /// missing, the payload really is gone, and <see cref="ExplainMissingPayloadAsync"/> says so.
        /// </para>
        /// </remarks>
        private async Task AssertPayloadVersionHasNotMovedAsync(
            InternalDriveFileId file,
            string payloadKey,
            UnixTimeUtcUnique resolvedUid,
            IOdinContext odinContext,
            Exception inner,
            PayloadDescriptor currentInHand = null)
        {
            // Storage paths are (fileId, key, uid), so "shares storage with" and "is the same version"
            // are one question, and PayloadDescriptor already answers it -- including the case-insensitive
            // key match that GetPayloadDescriptor does its own lookup with.
            var resolved = new PayloadDescriptor { Key = payloadKey, Uid = resolvedUid };

            // A header the caller already read settles it when it names a different version. Only when it
            // still names the missing one is a fresh read needed, to see a replacement that landed since.
            if (currentInHand == null || currentInHand.SharesStorageWith(resolved))
            {
                // Only the stored header can say a missing file is gone: a cached one may be stale (#2093).  Read without a
                // transaction, which would take the writer lock on a read
                var isMissing = inner is OdinFileHeaderHasCorruptPayloadException;
                var refreshed = isMissing
                    ? await longTermStorageManager.GetStoredFileHeaderAsync(file.DriveId, file.FileId, GetFileSystemType())
                    : await GetServerFileHeader(file, odinContext);
                if (refreshed?.FileMetadata.GetPayloadDescriptor(payloadKey)?.SharesStorageWith(resolved) == true)
                {
                    return;
                }

                if (isMissing)
                {
                    // The cached header named a version the stored one doesn't: drop it, under every key it may sit under,
                    // so later reads don't serve it too
                    await db.DriveMainIndexCached.InvalidateDriveAsync(file.DriveId);
                }
            }

            throw new OdinPayloadVersionGoneException(
                $"Payload '{payloadKey}' on file {file.FileId} was replaced while it was being read; " +
                $"the version that was resolved is gone. Re-read the file header for the current one.",
                inner);
        }

        public async Task<(Stream stream, ThumbnailDescriptor thumbnail)> GetThumbnailPayloadStreamAsync(InternalDriveFileId file,
            int width,
            int height,
            string payloadKey, UnixTimeUtcUnique payloadUid, IOdinContext odinContext, bool directMatchOnly = false)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanReadDriveAsync(file.DriveId, odinContext);

            TenantPathManager.AssertValidPayloadKey(payloadKey);

            //Note: calling to get the file header so we can ensure the caller can read this file
            var header = await this.GetServerFileHeader(file, odinContext);
            var thumbs = header?.FileMetadata.GetPayloadDescriptor(payloadKey)?.Thumbnails?.ToList();
            if (null == thumbs || !thumbs.Any())
            {
                return (Stream.Null, null);
            }

            var drive = await DriveManager.GetDriveAsync(file.DriveId);

            // One lookup, not two: FindMatchingThumbnail tries the exact size first and only then the
            // next size up, so the direct-match branch that used to sit here was asking the same
            // question and then repeating the read and its error handling.
            var thumb = DriveFileUtility.FindMatchingThumbnail(thumbs, width, height, directMatchOnly);
            if (null == thumb)
            {
                return (Stream.Null, null);
            }

            try
            {
                var stream = await longTermStorageManager.GetThumbnailStreamAsync(
                    drive, file.FileId, thumb.PixelWidth, thumb.PixelHeight, payloadKey, payloadUid);

                return (stream, thumb);
            }
            catch (Exception e)
            {
                if (drive.TargetDriveInfo == FeedApp.FeedDrive)
                {
                    return (Stream.Null, thumb);
                }

                await ExplainMissingPayloadAsync(file, payloadKey, payloadUid, odinContext, e,
                    header.FileMetadata.GetPayloadDescriptor(payloadKey));
                throw;
            }
        }

        public async Task<Guid> DeletePayload(InternalDriveFileId file, string key, Guid targetVersionTag, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            // The header written back is this one less the payload; the read also ensures the caller can read the file
            var header = await ReadHeaderAtVersionAsync(() => GetServerFileHeader(file, odinContext, confirmAMiss: true), targetVersionTag,
                read => _ = read ?? throw new OdinClientException($"No such file {file.FileId}", OdinClientErrorCode.FileNotFound));
            var descriptorIndex = header.FileMetadata.Payloads?.FindIndex(p => p.KeyEquals(key)) ?? -1;
            if (descriptorIndex == -1)
            {
                return Guid.Empty;
            }

            var descriptor = header.FileMetadata.Payloads![descriptorIndex];


            header.FileMetadata.Payloads!.RemoveAt(descriptorIndex);
            await UpdateActiveFileHeader(file, header, odinContext);

            var drive = await DriveManager.GetDriveAsync(file.DriveId);
            // Delete the payload from disk AFTER we update the header successfully
            await longTermStorageManager.TryHardDeletePayloadsOf(drive, header.FileMetadata, [descriptor]);

            return header.FileMetadata.VersionTag.GetValueOrDefault(); // this works because we pass header all the way
        }

        public async Task<ServerFileHeader> CreateServerFileHeader(InternalDriveFileId file, KeyHeader keyHeader, FileMetadata metadata,
            ServerMetadata serverMetadata, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            return await CreateServerHeaderInternal(file, keyHeader, metadata, serverMetadata, odinContext);
        }

        public async Task<EncryptedKeyHeader> EncryptKeyHeader(Guid driveId, KeyHeader keyHeader, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(driveId, odinContext);
            var drive = await this.DriveManager.GetDriveAsync(driveId);
            if (keyHeader is ClientLockedKeyHeader locked)
            {
                // Stored as the client locked it
                ZkDriveFiles.AssertDriveTakes(drive, locked.Type, GetFileSystemType());
                return locked.Locked;
            }

            ZkDriveFiles.AssertDriveTakes(drive, EncryptionType.Aes, GetFileSystemType());

            var storageKey = odinContext.PermissionsContext.GetDriveStorageKey(driveId);
            drive.AssertValidStorageKey(storageKey);

            var encryptedKeyHeader = EncryptedKeyHeader.EncryptKeyHeaderAes(keyHeader, keyHeader.Iv, ref storageKey);
            return encryptedKeyHeader;
        }

        /// <summary>
        /// Gives each of <paramref name="headers"/> its live shares, in one read, on a Private Share drive, for the
        /// callers who manage its shares (<c>includeShares</c>, docs/selective-share-pr3-plan.md, section 5;
        /// <see cref="SelectiveShareDrives.CallerManagesShares"/>); any other caller or drive gets none, and nothing is
        /// read.
        /// </summary>
        public async Task AttachSharesAsync(Guid driveId, IReadOnlyCollection<SharedSecretEncryptedFileHeader> headers,
            IOdinContext odinContext)
        {
            var drive = headers.Count == 0 ? null : await DriveManager.GetDriveAsync(driveId);
            if (drive?.IsSelectiveShare != true || !SelectiveShareDrives.CallerManagesShares(drive, odinContext.Caller))
            {
                return;
            }

            var now = UnixTimeUtc.Now();
            var rows = await db.DriveAclIndex.GetFileRowsAsync(driveId, headers.Select(h => h.FileId).ToList());
            var byFile = rows.Where(r => TableDriveAclIndex.IsLive(r, now)).ToLookup(r => r.fileId);
            foreach (var header in headers)
            {
                header.Shares = byFile[header.FileId].Select(ShareRow.From).ToList();
            }
        }

        /// <inheritdoc cref="IDriveAclAuthorizationService.FilesSharedWithCallerAsync"/>
        public Task<CallerShares> FilesSharedWithCallerAsync(StorageDrive drive, IReadOnlyCollection<ServerFileHeader> headers,
            IOdinContext odinContext) =>
            driveAclAuthorizationService.FilesSharedWithCallerAsync(drive, headers, odinContext);

        /// <summary>
        /// Whether the caller may see <paramref name="header"/> (<see cref="IDriveAclAuthorizationService.CallerMayReadAsync"/>),
        /// on <paramref name="drive"/>, which isn't archived; <paramref name="sharedWithCaller"/> as that takes it.
        /// </summary>
        public Task<bool> CallerMayReadFileOnLiveDrive(StorageDrive drive, ServerFileHeader header, IOdinContext odinContext,
            CallerShares sharedWithCaller = null)
        {
            drive?.AssertNotArchivedFor(odinContext);
            return driveAclAuthorizationService.CallerMayReadAsync(drive, header, odinContext, sharedWithCaller);
        }

        /// <param name="confirmAMiss">For a write: a cached "no such file" is read again past the cache (#2323)</param>
        public async Task<ServerFileHeader> GetServerFileHeader(InternalDriveFileId file, IOdinContext odinContext,
            bool confirmAMiss = false) =>
            (await GetServerFileHeaderAndSharesAsync(file, odinContext, confirmAMiss)).header;

        /// <summary><see cref="GetServerFileHeader"/>, with the caller's shares its read rule asked (null as that answers).</summary>
        private async Task<(ServerFileHeader header, CallerShares shares)> GetServerFileHeaderAndSharesAsync(InternalDriveFileId file,
            IOdinContext odinContext, bool confirmAMiss = false)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            // A sender changing a file they sent may hold drive Write alone, which the overwrite asked; the header load asks
            // drive Read when the file isn't theirs to change unread
            if (odinContext.SendersOwnFile?.File != file)
            {
                await AssertCanReadDriveAsync(file.DriveId, odinContext);
            }

            var (header, shares, _) = await ReadForCallerAsync(file, odinContext, confirmAMiss: confirmAMiss);

            if (header == null)
            {
                return (null, null);
            }

            AssertValidFileSystemType(header.ServerMetadata);
            return (header, shares);
        }

        /// <param name="aclDeniedAsMissing">Answer null, as for a missing file, when the file's ACL denies the caller,
        /// instead of throwing; the drive-level checks still throw.</param>
        /// <param name="includeExpired">True for a delete, which must still see a file whose TTL is due but not yet removed</param>
        public async Task<ServerFileHeader> GetServerFileHeaderForWriting(InternalDriveFileId file, IOdinContext odinContext,
            bool aclDeniedAsMissing = false, bool includeExpired = false)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanWriteToDrive(file.DriveId, odinContext);
            var header = await GetServerFileHeaderInternal(file, odinContext, includeExpired, aclDeniedAsMissing, confirmAMiss: true);

            if (header == null)
            {
                return null;
            }

            AssertValidFileSystemType(header.ServerMetadata);
            return header;
        }

        /// <summary>
        /// Gets the <see cref="FileSystemType"/> of the target file and only enforces the Read
        /// permission; allowing you to determine the file system type when you don't have it.
        /// </summary>
        public async Task<FileSystemType> ResolveFileSystemType(InternalDriveFileId file, IOdinContext odinContext)
        {
            await AssertCanReadOrWriteToDriveAsync(file.DriveId, odinContext);

            var header = await GetServerFileHeaderInternal(file, odinContext, confirmAMiss: true);
            if (header == null)
            {
                throw new OdinSystemException($"Failed to resolve file system type, header does not exist for file id {file}");
            }

            return header.ServerMetadata.FileSystemType;
        }

        /// <param name="startExpiryClock">
        /// Whether this read counts as "someone opened it" for an expire-after-first-read Ttl. Opt-in,
        /// and only the caller-facing payload endpoint passes true. Plenty of internal callers stream a
        /// payload for their own reasons - packaging it for a peer transfer, publishing static content,
        /// reading a contact photo - and none of those are a reader opening the file. Defaulting this
        /// to false means a new internal caller cannot silently start burning files.
        /// </param>
        public async Task<PayloadStream> GetPayloadStreamAsync(InternalDriveFileId file, string key, FileChunk chunk,
            IOdinContext odinContext, bool startExpiryClock = false)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanReadDriveAsync(file.DriveId, odinContext);
            TenantPathManager.AssertValidPayloadKey(key);

            //Note: calling to get the file header will also
            //ensure the caller can touch this file.
            var header = await GetServerFileHeader(file, odinContext);
            if (header == null)
            {
                return null;
            }

            var descriptor = header.FileMetadata.GetPayloadDescriptor(key);

            if (descriptor == null)
            {
                return null;
            }

            // Every reader's range is resolved here, before anything is opened (or an expiry clock started)
            var range = chunk?.ResolveAgainst(descriptor.BytesWritten);

            if (startExpiryClock)
            {
                await TryResolveTtlOnFirstReadAsync(header, odinContext);
            }

            var drive = await DriveManager.GetDriveAsync(file.DriveId);
            try
            {
                return await OpenPayloadStreamAsync(drive, file.FileId, descriptor, range);
            }
            catch (OdinFileHeaderHasCorruptPayloadException e)
            {
                if (drive.TargetDriveInfo == FeedApp.FeedDrive)
                {
                    return null;
                }

                await ExplainMissingPayloadAsync(file, key, descriptor.Uid, odinContext, e);
                throw;
            }
        }

        /// <summary>
        /// The stored payloads of <paramref name="file"/> that <paramref name="copies"/> name, each with its copy, in that order;
        /// null or empty names every payload, under its own key.  For a new file on <paramref name="targetDriveId"/> to copy
        /// (V2 <c>files/copy</c>): read as <paramref name="odinContext"/>, an owner caller, since only the owner's own clients
        /// copy within the identity, who must be able to read it.  Not from a file with a Ttl, whose copy would outlive it,
        /// nor one whose payloads another identity stores, nor one with none.  The new file is encrypted as the source is,
        /// since the bytes are copied as they are, and has its file key: so one a client locked is copied only to a
        /// zero-knowledge drive, as anywhere else the server would be given that key.
        /// </summary>
        public async Task<List<(PayloadCopy Copy, PayloadToCopy Stored)>> GetPayloadsToCopyAsync(InternalDriveFileId file,
            List<PayloadCopy> copies, Guid targetDriveId, bool isEncrypted, IOdinContext odinContext)
        {
            odinContext.Caller.AssertCallerIsOwner();

            var drive = await DriveManager.GetDriveAsync(file.DriveId, failIfInvalid: true);
            var header = await GetServerFileHeader(file, odinContext);
            AssertNotDeletedForPayloads(header);
            if (header == null)
            {
                throw new OdinClientException("The payload to copy does not exist", OdinClientErrorCode.FileNotFound);
            }

            var metadata = header.FileMetadata;
            if (!FileTtl.IsNever(metadata.Ttl) || metadata.PayloadsAreRemote)
            {
                throw new OdinClientException("A payload can't be copied from a file that expires, or whose payloads are remote",
                    OdinClientErrorCode.InvalidUpload);
            }

            if (metadata.IsEncrypted != isEncrypted)
            {
                throw new OdinClientException("A payload is copied as it is stored, so both files must be encrypted or neither",
                    OdinClientErrorCode.InvalidUpload);
            }

            if (ZkDriveFiles.IsClientLocked(header) && !(await DriveManager.GetDriveAsync(targetDriveId, failIfInvalid: true)).IsZeroKnowledge)
            {
                throw new OdinClientException("A payload whose file key the server doesn't hold is copied only to a zero-knowledge drive",
                    OdinClientErrorCode.InvalidUpload);
            }

            if (copies is not { Count: > 0 })
            {
                copies = (metadata.Payloads ?? []).Select(p => new PayloadCopy { SourcePayloadKey = p.Key, TargetPayloadKey = p.Key })
                    .ToList();
                if (copies.Count == 0)
                {
                    throw new OdinClientException("The file to copy has no payloads", OdinClientErrorCode.InvalidUpload);
                }
            }

            var payloads = new List<(PayloadCopy, PayloadToCopy)>();
            foreach (var copy in copies)
            {
                var descriptor = metadata.GetPayloadDescriptor(copy.SourcePayloadKey)
                                 ?? throw new OdinClientException("The payload to copy does not exist", OdinClientErrorCode.FileNotFound);

                var isStored = await longTermStorageManager.PayloadExistsOnDiskAsync(drive, file.FileId, descriptor);
                foreach (var thumbnail in descriptor.Thumbnails ?? [])
                {
                    isStored = isStored && await longTermStorageManager.ThumbnailExistsOnDiskAsync(drive, file.FileId, descriptor, thumbnail);
                }

                if (!isStored)
                {
                    await ExplainMissingPayloadAsync(file, descriptor.Key, descriptor.Uid, odinContext,
                        new OdinFileHeaderHasCorruptPayloadException($"The payload to copy, {descriptor.Key} of {file}, or a thumbnail of it, is not in the store"));
                }

                payloads.Add((copy, new PayloadToCopy(file, descriptor, header.EncryptedKeyHeader?.Iv)));
            }

            return payloads;
        }

        /// <summary>
        /// Opens the payload, or <paramref name="range"/> of it (already resolved against the payload).
        /// </summary>
        private async Task<PayloadStream> OpenPayloadStreamAsync(StorageDrive drive, Guid fileId, PayloadDescriptor descriptor,
            FileChunk range)
        {
            var stream = await longTermStorageManager.GetPayloadStreamAsync(drive, fileId, descriptor, range);
            return new PayloadStream(descriptor, stream.Length, stream)
            {
                ContentRange = range == null
                    ? null
                    : new ContentRangeHeaderValue(range.Start, range.Start + range.Length!.Value - 1, descriptor.BytesWritten)
            };
        }

        public async Task<bool> FileExists(InternalDriveFileId file, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanReadOrWriteToDriveAsync(file.DriveId, odinContext);
            var drive = await DriveManager.GetDriveAsync(file.DriveId);
            return await longTermStorageManager.HeaderFileExists(drive, file.FileId, GetFileSystemType());
        }

        /// <param name="expectedVersionTag">When set, the delete only goes ahead if the file is still at this
        /// version, so it cannot wipe an edit the caller has not seen (#1903). The tombstone write is itself
        /// conditional on the tag read here, which closes the gap between this check and the write. When not set, the
        /// file is deleted at whatever version it is: a write that lands in that gap makes it read the file again.</param>
        /// <param name="tombstoneOptions">What the tombstone keeps beyond the default; null is the default</param>
        /// <returns>The tombstone's times; null when the delete failed. A delete without a version that loses to another
        /// delete writes nothing, raises no event, and answers that delete's tombstone, which keeps what that delete
        /// asked for, not <paramref name="tombstoneOptions"/>. A retry answers fileNotFound when the write it lost to hid the
        /// file from the caller, and versionTagMismatch when that write took the caller's write rights, or when it loses
        /// <see cref="RacingWriteAttempts"/> times in a row.</returns>
        public async Task<WriteTimes> SoftDeleteLongTermFile(InternalDriveFileId file, IOdinContext odinContext,
            WriteSecondDatabaseRowBase markComplete, Guid? expectedVersionTag = null, TombstoneOptions tombstoneOptions = null)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanWriteToDrive(file.DriveId, odinContext);

            for (var attempt = 1;; attempt++)
            {
                // A retry's file may have been hidden from the caller by the write it lost to: missing, as the batch says
                var existingHeader = await ReadHeaderAsync(() => GetServerFileHeaderInternal(file, odinContext, includeExpired: true,
                                         aclDeniedAsMissing: attempt > 1, confirmAMiss: true), pastTheCache: attempt > 1)
                                     ?? throw new OdinClientException("Cannot delete a file that does not exist", OdinClientErrorCode.FileNotFound);
                AssertVersionTagMatches(existingHeader, expectedVersionTag);
                if (attempt > 1 && existingHeader.FileMetadata.FileState == FileState.Deleted)
                {
                    return await LostToADeleteAsync(file, existingHeader, markComplete, odinContext);
                }

                try
                {
                    var tombstone = await WriteDeletedFileHeader(existingHeader, odinContext, markComplete, tombstoneOptions);
                    return tombstone == null
                        ? null
                        : WriteTimes.Of(file, tombstone.FileMetadata, odinContext);
                }
                catch (OdinSecurityException) when (attempt > 1)
                {
                    // The write it lost to also took the caller's write rights (a Private Share member's share):
                    // the file changed since the caller acted, as without the retry the first round would have said
                    throw new OdinClientException("The file changed since it was read", OdinClientErrorCode.VersionTagMismatch);
                }
                catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.VersionTagMismatch && !expectedVersionTag.HasValue)
                {
                    if (attempt == RacingWriteAttempts)
                    {
                        _logger.LogWarning("Soft delete of file {file} lost to another write {attempts} times; giving up", file, attempt);
                        throw;
                    }

                    _logger.LogDebug("Soft delete of file {file} raced another write; reading it again", file);
                }
            }
        }

        /// <summary>
        /// A delete without a version that lost to another delete: the file is deleted, by that one tombstone, which keeps
        /// what its own delete asked for (tombstoneOptions included). A Private Share member's write rights were asked on
        /// the first attempt, before its conditional write (<see cref="WriteFileHeaderInternal"/>), so only a member who may
        /// write gets here. An inbox delete completes its record; a failure there answers null, as
        /// <see cref="WriteDeletedFileHeader"/> does, so the inbox tries it again.
        /// </summary>
        private async Task<WriteTimes> LostToADeleteAsync(InternalDriveFileId file, ServerFileHeader tombstone,
            WriteSecondDatabaseRowBase markComplete, IOdinContext odinContext)
        {
            if (markComplete != null)
            {
                try
                {
                    await using var tx = await db.BeginStackedTransactionAsync();
                    if (await markComplete.ExecuteAsync() != 1)
                    {
                        _logger.LogError("Unable to mark the inbox record of file {file} as completed", file);
                        return null;
                    }

                    tx.Commit();
                }
                catch (Exception e) when (e is not OdinClientException and not OdinSecurityException)
                {
                    _logger.LogError(e, "Unable to mark the inbox record of file {file} as completed", file);
                    return null;
                }
            }

            return WriteTimes.Of(file, tombstone.FileMetadata, odinContext);
        }

        /// <summary>A file's times after a write</summary>
        /// <param name="Updated">Its modified time after the request's own changes, as the change feed shows it</param>
        /// <param name="VersionUpdated">When it got its version tag (<see cref="DriveFileUtility.VersionUpdatedOf"/>)</param>
        public record WriteTimes(UnixTimeUtc Updated, UnixTimeUtc? VersionUpdated)
        {
            public static WriteTimes Of(InternalDriveFileId file, FileMetadata written, IOdinContext odinContext) =>
                new(UpdatedAfterOwnWrites(file, written.Updated, odinContext), DriveFileUtility.VersionUpdatedOf(written));
        }

        /// <summary>
        /// The header-update paths' answer for an existing header they cannot change: 4106 when it does not exist,
        /// 4002 when it is not active (a tombstone). The archival-status batch reports these codes per file, so keep
        /// them stable.
        /// </summary>
        private static void AssertActiveForUpdate(ServerFileHeader header)
        {
            if (null == header)
            {
                throw new OdinClientException("Cannot update a file that does not exist", OdinClientErrorCode.FileNotFound);
            }

            if (header.FileMetadata.FileState != FileState.Active)
            {
                throw new OdinClientException("Cannot update a non-active file", OdinClientErrorCode.CannotUpdateNonActiveFile);
            }
        }

        /// <summary>
        /// Refuses with <see cref="OdinClientErrorCode.VersionTagMismatch"/> unless <paramref name="header"/> is at
        /// <paramref name="expectedVersionTag"/> (no tag, no check).  A write that rebuilds a header it read reads it through
        /// <see cref="ReadHeaderAtVersionAsync"/>, which calls it: the write itself checks only the caller's tag against the
        /// row, so a header read at another version (a stale cache, #2093) would pass and undo whatever changed since.
        /// </summary>
        public static void AssertVersionTagMatches(ServerFileHeader header, Guid? expectedVersionTag)
        {
            if (expectedVersionTag.HasValue && header?.FileMetadata.VersionTag != expectedVersionTag)
            {
                throw new OdinClientException($"Mismatching version tag {expectedVersionTag}", OdinClientErrorCode.VersionTagMismatch);
            }
        }

        public async Task HardDeleteLongTermFile(InternalDriveFileId file, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanWriteToDrive(file.DriveId, odinContext);

            var fileHeader = await GetServerFileHeaderInternal(file, odinContext, includeExpired: true, confirmAMiss: true);
            if (fileHeader != null)
            {
                await HardDeleteHeaderAsync(file, fileHeader, expectedVersionTag: null, odinContext);
            }
        }

        /// <summary>
        /// Hard-deletes the file, active or a tombstone, only while it is still at <paramref name="expectedVersionTag"/>
        /// (4160 otherwise, checked here and again atomically by the delete itself).  Unlike the unversioned delete, which treats a
        /// missing file as done, a file that is missing or hidden from the caller by its ACL is FileNotFound: the caller
        /// named a version of it.
        /// </summary>
        public async Task HardDeleteLongTermFile(InternalDriveFileId file, Guid expectedVersionTag, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanWriteToDrive(file.DriveId, odinContext);

            // Not redundant with the DELETE's own check: the payloads removed and the header published are this read's,
            // so it must be the version the DELETE removes (a stale cached read would otherwise strand the newer payloads)
            var fileHeader = await ReadHeaderAtVersionAsync(
                () => GetServerFileHeaderInternal(file, odinContext, includeExpired: true, aclDeniedAsMissing: true, confirmAMiss: true),
                expectedVersionTag, header => _ = header ??
                    throw new OdinClientException("Cannot delete a file that does not exist", OdinClientErrorCode.FileNotFound));
            await HardDeleteHeaderAsync(file, fileHeader, expectedVersionTag, odinContext);
        }

        private async Task HardDeleteHeaderAsync(InternalDriveFileId file, ServerFileHeader fileHeader, Guid? expectedVersionTag,
            IOdinContext odinContext)
        {
            var drive = await DriveManager.GetDriveAsync(file.DriveId);

            // A hard delete writes no header, so it asks here what every header write asks of a member
            await AssertMemberMayWriteAsync(drive, fileHeader, odinContext);

            await longTermStorageManager.HardDeleteAsync(drive, fileHeader.FileMetadata, expectedVersionTag);

            if (await TryShouldRaiseDriveEventAsync(file))
            {
                await TryPublishAsync(new DriveFileDeletedNotification
                {
                    IsHardDelete = true,
                    File = file,
                    // As a soft delete does: the header the file had, so clients learn which file went (nothing is left
                    // of it, hence no ServerFileHeader, which is how handlers tell a hard delete from a soft one)
                    PreviousServerFileHeader = fileHeader,
                    ServerFileHeader = null,
                    OdinContext = odinContext,
                });
            }
        }

        public async Task<(bool success, List<PayloadDescriptor> payloads)> CommitNewFile(
            InternalDriveFileId originFile, KeyHeader keyHeader,
            FileMetadata newMetadata, ServerMetadata serverMetadata,
            bool? ignorePayload, IOdinContext odinContext, StagingArea sourceArea, Guid? useThisVersionTag = null, WriteSecondDatabaseRowBase markComplete = null,
            IReadOnlyDictionary<string, PayloadToCopy> payloadsToCopy = null)
        {
            await AssertDriveIsNotArchived(originFile.DriveId, odinContext);
            await AssertCanWriteToDrive(originFile.DriveId, odinContext);
            var drive = await DriveManager.GetDriveAsync(originFile.DriveId);

            ignorePayload = ignorePayload.GetValueOrDefault(false) || newMetadata.PayloadsAreRemote;

            var targetFile = originFile;
            newMetadata.File = targetFile; // this is a new file so we can use the same fileId from the incoming file
            serverMetadata.FileSystemType = GetFileSystemType();

            // First copy and prepare everything we need
            if (!ignorePayload.GetValueOrDefault(false))
            {
                await CopyPayloadsAndThumbnailsToLongTermStorage(originFile, targetFile, newMetadata.Payloads ?? [], drive, sourceArea,
                    payloadsToCopy: payloadsToCopy);
            }

            // set the version tag null on a new file sine it will be handled by the
            // db and this stops conflicts if someone passes in useThisVersionTag 
            newMetadata.VersionTag = null;

            var serverHeader = await CreateServerHeaderInternal(targetFile, keyHeader, newMetadata, serverMetadata, odinContext);
            bool success = false;

            try
            {
                await AssertPayloadsExistOnFileSystemAsync(serverHeader);

                await using (var tx = await db.BeginStackedTransactionAsync())
                {
                    // Now commit the file header to the database and the inbox record in one transaction
                    await WriteNewFileHeader(targetFile, serverHeader, odinContext, useThisVersionTag: useThisVersionTag);

                    _logger.LogDebug("{method} -> markComplete {message}",
                        nameof(CommitNewFile),
                        markComplete == null ? "is not configured" : "will be called");

                    if (markComplete != null)
                    {
                        int n = await markComplete.ExecuteAsync();
                        if (n != 1)
                            throw new OdinSystemException("Hum, unable to mark the inbox record as completed, aborting");
                    }

                    tx.Commit();
                    success = true;
                }

                await TryScheduleExpiryAsync(serverHeader, odinContext);

                if (serverHeader != null && await TryShouldRaiseDriveEventAsync(targetFile))
                {
                    await TryPublishAsync(new DriveFileAddedNotification
                    {
                        File = originFile,
                        ServerFileHeader = serverHeader,
                        OdinContext = odinContext,
                    });
                }
            }
            finally
            {
                if (!success && !ignorePayload.GetValueOrDefault())
                {
                    // clean up the newly copied payloads since we failed to update the header 
                    await longTermStorageManager.TryHardDeleteCopiedPayloads(drive, targetFile.FileId, newMetadata.Payloads);
                }
            }

            return (success, newMetadata.Payloads);
        }

        public async Task<(bool success, List<PayloadDescriptor> payloads)> OverwriteFile(
            InternalDriveFileId originFile, InternalDriveFileId targetFile,
            KeyHeader keyHeader, FileMetadata newMetadata,
            ServerMetadata serverMetadata, bool? ignorePayload, IOdinContext odinContext, WriteSecondDatabaseRowBase markComplete,
            StagingArea sourceArea, Guid? useThisVersionTag = null, bool changedByPeer = false)
        {
            await AssertDriveIsNotArchived(targetFile.DriveId, odinContext);
            await AssertCanWriteToDrive(targetFile.DriveId, odinContext);
            var drive = await DriveManager.GetDriveAsync(targetFile.DriveId);
            // The new payloads are copied in only when they are stored here; the replaced ones are deleted per the old
            // header, which may hold local payloads even when the new one's are remote (#2108)
            var keepStoredPayloads = ignorePayload.GetValueOrDefault(false);
            var copyPayloads = !keepStoredPayloads && !newMetadata.PayloadsAreRemote;

            List<PayloadDescriptor> payloads = [];
            CallerShares shares = null;
            var existingServerHeader = await ReadHeaderAtVersionAsync(async () =>
            {
                (var header, shares) = await GetServerFileHeaderAndSharesAsync(targetFile, odinContext, confirmAMiss: true);
                return header;
            }, newMetadata.VersionTag, AssertActiveForUpdate);

            // A member overwrites a shared file through a live share with Write on it: asked before any payload is
            // copied, since a copy may land on a live object (a sender's own uid), with the shares its read was let in by.
            // The header write asks again
            if (GetFileSystemType() == FileSystemType.Standard && SelectiveShareDrives.RowsDecideFor(drive, odinContext.Caller))
            {
                await AssertMayWriteStoredFileAsync(drive, existingServerHeader, odinContext, shares);
            }

            // docs/file-access.md, "Changing a file you sent"
            ZkDriveFiles.AssertMayReplace(existingServerHeader, keyHeader, odinContext);

            newMetadata.TransitCreated = existingServerHeader.FileMetadata.TransitCreated;
            SetTransitUpdated(existingServerHeader.FileMetadata, newMetadata, changedByPeer);
            newMetadata.OriginalAuthor = existingServerHeader.FileMetadata.OriginalAuthor;
            newMetadata.SenderOdinId = existingServerHeader.FileMetadata.SenderOdinId;
            newMetadata.SetCreatedModifiedWithDatabaseValue(existingServerHeader.FileMetadata.Created,
                existingServerHeader.FileMetadata.Updated);

            //Only overwrite the globalTransitId if one is already set; otherwise let a file update set the ID (useful for mail-app drafts)
            if (existingServerHeader.FileMetadata.GlobalTransitId != null)
            {
                newMetadata.GlobalTransitId = existingServerHeader.FileMetadata.GlobalTransitId;
            }

            newMetadata.FileState = existingServerHeader.FileMetadata.FileState;
            newMetadata.ReactionPreview = existingServerHeader.FileMetadata.ReactionPreview;
            // Not written here (a column of its own), but the event this write raises shows the file's own (#2187)
            newMetadata.LocalAppData = existingServerHeader.FileMetadata.LocalAppData;
            ApplyShortenOnlyTtl(existingServerHeader.FileMetadata, newMetadata);

            newMetadata.File = existingServerHeader.FileMetadata.File;
            //Note: our call to GetServerFileHeader earlier validates the existing
            serverMetadata.FileSystemType = existingServerHeader.ServerMetadata.FileSystemType;

            payloads = newMetadata.Payloads ?? [];

            // Before any payload is copied, so a refusal leaves nothing behind.  On a normal drive even an
            // unencrypted overwrite locks a key header, so it needs the drive's storage key: that is what keeps
            // a caller without it (a guest on a public drive) from overwriting other people's files.  A
            // zero-knowledge drive has no storage key to ask for, so an unencrypted file there gets none.
            var encryptedKeyHeader = newMetadata.IsEncrypted || !drive.IsZeroKnowledge
                ? await EncryptKeyHeader(originFile.DriveId, keyHeader, odinContext)
                : EncryptedKeyHeader.Empty();

            // Snapshot what the committed header points at before anything is copied over it. Both the mid-copy
            // rollback and the post-commit-failure rollback below must leave these objects alone.
            var committedPayloads = existingServerHeader.FileMetadata.Payloads?.ToList() ?? [];

            if (copyPayloads)
            {
                await CopyPayloadsAndThumbnailsToLongTermStorage(originFile, targetFile, payloads, drive, sourceArea,
                    committedPayloads);
            }

            bool success = false;

            var serverHeader = new ServerFileHeader()
            {
                EncryptedKeyHeader = encryptedKeyHeader,
                FileMetadata = newMetadata,
                ServerMetadata = serverMetadata
            };

            try
            {
                await AssertPayloadsExistOnFileSystemAsync(serverHeader);
                await using (var tx = await db.BeginStackedTransactionAsync())
                {
                    // Now commit the file header to the database and the inbox record in one transaction
                    await WriteFileHeaderInternal(serverHeader, odinContext, useThisVersionTag);
                    _logger.LogDebug("{method} -> markComplete {message}",
                        nameof(OverwriteFile),
                        markComplete == null ? "is not configured" : "will be called");

                    if (markComplete != null)
                    {
                        int n = await markComplete.ExecuteAsync();
                        if (n != 1)
                            throw new OdinSystemException("Hum, unable to mark the inbox record as completed, aborting");
                    }

                    tx.Commit();
                    success = true;
                }

                // The TTL may have been shortened by this write; queue a delete for the new time. The
                // job already queued for the old time re-reads the header and no-ops if it lost the race.
                await TryScheduleExpiryAsync(serverHeader, odinContext);

                if (serverHeader != null)
                {
                    await PublishFileChangedAsync(targetFile, serverHeader, odinContext);
                }
            }
            finally
            {
                if (success)
                {
                    // TryHardDeletePayloadsOf leaves an old header's remote payloads alone
                    if (!keepStoredPayloads)
                    {
                        //Since this method is a full overwrite, zombies are all payloads on the file being
                        //overwritten, except any the incoming header reuses in place: a peer retransmit carries the
                        //sender's original descriptor, so an incoming payload can share Key and Uid (and therefore
                        //its stored object) with the one it replaces. Deleting that would destroy live bytes.
                        var zombiePayloads = PayloadStorage.ExcludeStillLive(committedPayloads, payloads);
                        await longTermStorageManager.TryHardDeletePayloadsOf(drive, existingServerHeader.FileMetadata, zombiePayloads);
                    }
                }
                else
                {
                    if (copyPayloads)
                    {
                        // The header was never replaced, so the old one still references committedPayloads. Roll back
                        // only the incoming copies that live at their own objects.
                        await longTermStorageManager.TryHardDeleteCopiedPayloads(drive, targetFile.FileId,
                            PayloadStorage.ExcludeStillLive(payloads, committedPayloads));
                    }
                }
            }

            return (success, payloads);
        }

        public async Task<Guid> UpdatePayloads(
            InternalDriveFileId originFile,
            InternalDriveFileId targetFile,
            List<PayloadDescriptor> incomingPayloads,
            IOdinContext odinContext,
            Guid expectedVersionTag)
        {
            await AssertDriveIsNotArchived(targetFile.DriveId, odinContext);
            await AssertCanWriteToDrive(targetFile.DriveId, odinContext);

            var drive = await DriveManager.GetDriveAsync(targetFile.DriveId);

            // The payloads replaced below are the ones this header lists
            var existingServerHeader = await ReadHeaderAtVersionAsync(() => GetServerFileHeader(targetFile, odinContext, confirmAMiss: true),
                expectedVersionTag, AssertActiveForUpdate);

            AssertPayloadsAreStoredHere(existingServerHeader);

            // Snapshot the committed payload set: existingServerHeader is mutated in place further down, and both
            // cleanup paths below have to reason about what the DB header referenced before that.
            var committedPayloads = existingServerHeader.FileMetadata.Payloads?.ToList() ?? [];

            // zombies will be those payloads that we overwrite, minus any the incoming set reuses in place
            // (same Key and Uid resolves to the same stored object, so deleting it would destroy live bytes)
            var zombiePayloads = PayloadStorage.ExcludeStillLive(
                committedPayloads
                    .Where(existingPayload => incomingPayloads.Any(incomingPayload => incomingPayload.KeyEquals(existingPayload))),
                incomingPayloads);

            try
            {
                //Note: we do not delete existing payloads.  this feature adds or overwrites existing ones
                await CopyPayloadsAndThumbnailsToLongTermStorage(originFile, targetFile, incomingPayloads, drive,
                    StagingArea.Upload, committedPayloads);

                // get all the existing payloads that are not in the incoming list, we'll keep these
                var payloadsToKeep = existingServerHeader.FileMetadata.Payloads.Where(
                    existingPayload => incomingPayloads.All(incomingPayload => !incomingPayload.KeyEquals(existingPayload)));

                var allPayloads = incomingPayloads.Concat(payloadsToKeep).ToList();

                existingServerHeader.FileMetadata.Payloads = allPayloads;

                await WriteFileHeaderInternal(existingServerHeader, odinContext);
            }
            catch (Exception)
            {
                // The header write failed, so the committed header still references committedPayloads; only the
                // incoming copies that landed on their own objects are safe to reclaim.
                await longTermStorageManager.TryHardDeleteCopiedPayloads(drive, targetFile.FileId,
                    PayloadStorage.ExcludeStillLive(incomingPayloads, committedPayloads));
                throw;
            }

            try
            {
                await PublishFileChangedAsync(targetFile, existingServerHeader, odinContext);
            }
            finally
            {
                // Remove the replaced payloads (only if DB successful)
                await longTermStorageManager.TryHardDeletePayloadsOf(drive, existingServerHeader.FileMetadata, zombiePayloads);
            }

            return existingServerHeader.FileMetadata.VersionTag.GetValueOrDefault();
        }

        /// <param name="newKeyHeader">
        /// The new IV, which the stored file key joins; on a zero-knowledge drive, the new key header itself
        /// (<see cref="ClientLockedKeyHeader"/>), stored as sent
        /// </param>
        public async Task OverwriteMetadata(KeyHeader newKeyHeader, InternalDriveFileId targetFile, FileMetadata newMetadata,
            ServerMetadata newServerMetadata,
            IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(targetFile.DriveId, odinContext);
            await AssertCanWriteToDrive(targetFile.DriveId, odinContext);

            var existingServerHeader = await ReadHeaderAtVersionAsync(() => GetServerFileHeader(targetFile, odinContext, confirmAMiss: true),
                newMetadata.VersionTag, AssertActiveForUpdate);

            await OverwriteMetadataInternal(newKeyHeader, existingServerHeader, newMetadata, newServerMetadata, odinContext);

            await PublishFileChangedAsync(targetFile, existingServerHeader, odinContext);
        }

        /// <summary>
        /// Changes the file's reaction summary: <paramref name="change"/> gets the stored one (null when it has none) and
        /// returns the new one, or null to leave it.  One read, as a reaction asks: drive <c>React</c>, <c>Comment</c> or
        /// <c>Write</c>, not the read rule, since reacting reads nothing of the file (a peer reacting on a Private drive
        /// can't read it).
        /// </summary>
        public async Task ChangeReactionSummary(InternalDriveFileId targetFile, Func<ReactionSummary, ReactionSummary> change,
            IOdinContext odinContext)
        {
            var (drive, existingHeader) = await ReactionSummaryHeaderAsync(targetFile, odinContext);
            var summary = existingHeader == null ? null : change(existingHeader.FileMetadata.ReactionPreview);
            if (summary != null)
            {
                await SaveReactionSummaryAsync(drive, existingHeader, summary, odinContext);
            }
        }

        public async Task UpdateReactionSummary(InternalDriveFileId targetFile, ReactionSummary summary, IOdinContext odinContext)
        {
            var (drive, existingHeader) = await ReactionSummaryHeaderAsync(targetFile, odinContext);
            _ = existingHeader ?? throw new OdinClientException($"No such file {targetFile.FileId}", OdinClientErrorCode.FileNotFound);
            await SaveReactionSummaryAsync(drive, existingHeader, summary ?? new ReactionSummary(), odinContext);
        }

        private async Task<(StorageDrive drive, ServerFileHeader header)> ReactionSummaryHeaderAsync(InternalDriveFileId targetFile,
            IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(targetFile.DriveId, odinContext);
            odinContext.PermissionsContext.AssertHasAtLeastOneDrivePermission(targetFile.DriveId,
                DrivePermission.React,
                DrivePermission.Comment,
                DrivePermission.Write);

            var drive = await DriveManager.GetDriveAsync(targetFile.DriveId);
            return (drive, await longTermStorageManager.GetServerFileHeader(drive, targetFile.FileId, GetFileSystemType(), confirmAMiss: true));
        }

        private async Task SaveReactionSummaryAsync(StorageDrive drive, ServerFileHeader existingHeader, ReactionSummary summary,
            IOdinContext odinContext)
        {
            var targetFile = existingHeader.FileMetadata.File;
            existingHeader.FileMetadata.ReactionPreview = summary;

            await longTermStorageManager.SaveReactionHistory(drive, targetFile.FileId, summary);

            if (await TryShouldRaiseDriveEventAsync(targetFile))
            {
                // Re-read so the notification carries a snapshot consistent with what was just
                // persisted: the bumped `modified`/updated timestamp and the current localReactions
                // (the group reaction flow updates localReactions before this runs). Publishing the
                // pre-write `existingHeader` previously emitted a stale statisticsChanged (old
                // `updated` and missing the reaction it announces).
                var refreshedHeader =
                    await longTermStorageManager.GetServerFileHeader(drive, targetFile.FileId, GetFileSystemType())
                    ?? existingHeader;

                await TryPublishAsync(new ReactionPreviewUpdatedNotification
                {
                    File = targetFile,
                    ServerFileHeader = refreshedHeader,
                    // The summary of everyone's reactions, not the writer's own change
                    OdinContext = OdinContextUpgrades.ForOthersWrites(odinContext),
                });
            }
        }

        public async Task InitiateTransferHistoryAsync(InternalDriveFileId file, OdinId recipient, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanReadOrWriteToDriveAsync(file.DriveId, odinContext);

            //
            // Get and validate the header
            //
            var drive = await DriveManager.GetDriveAsync(file.DriveId);

            var header = await longTermStorageManager.GetServerFileHeader(drive, file.FileId, GetFileSystemType(), confirmAMiss: true);
            AssertValidFileSystemType(header.ServerMetadata);

            var (updatedHistory, modifiedTime) =
                await longTermStorageManager.InitiateTransferHistoryAsync(drive.Id, file.FileId, recipient);

            // note: I'm just avoiding re-reading the file.
            header.ServerMetadata.TransferHistory = updatedHistory;
            header.FileMetadata.SetCreatedModifiedWithDatabaseValue(header.FileMetadata.Created, modifiedTime);

            await PublishFileChangedAsync(file, header, odinContext, ignoreFeedDistribution: true, ignoreReactionPreviewCalculation: true);
        }

        public async Task<bool> UpdateTransferHistory(InternalDriveFileId file, OdinId recipient, UpdateTransferHistoryData updateData,
            IOdinContext odinContext, WriteSecondDatabaseRowBase markComplete)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            await AssertCanReadOrWriteToDriveAsync(file.DriveId, odinContext);

            bool success = false;

            try
            {
                //
                // Get and validate the header
                //
                var drive = await DriveManager.GetDriveAsync(file.DriveId);
                var header = await longTermStorageManager.GetServerFileHeader(drive, file.FileId, GetFileSystemType(), confirmAMiss: true);
                AssertValidFileSystemType(header.ServerMetadata);

                _logger.LogDebug(
                    "Updating transfer history success on file:{file} for recipient:{recipient} Version:{versionTag}\t Status:{status}\t IsInOutbox:{outbox}\t ReadByRecipientTimestamp: {readTs}",
                    file,
                    recipient,
                    updateData.VersionTag,
                    updateData.LatestTransferStatus,
                    updateData.IsInOutbox,
                    updateData.ReadByRecipientTimestamp);

                await using (var tx = await db.BeginStackedTransactionAsync())
                {
                    var (updatedHistory, modifiedTime) = await longTermStorageManager.SaveTransferHistoryAsync(
                        drive.Id, file.FileId, recipient, updateData);

                    _logger.LogDebug("{method} -> markComplete {message}",
                        nameof(UpdateTransferHistory),
                        markComplete == null ? "is not configured" : "will be called");

                    if (markComplete != null)
                    {
                        int n = await markComplete.ExecuteAsync();
                        if (n != 1)
                            throw new OdinSystemException("Hum, unable to mark the inbox record as completed, aborting");
                    }

                    tx.Commit();
                    success = true;

                    // note: I'm just avoiding re-reading the file.
                    header.ServerMetadata.TransferHistory = updatedHistory;
                    header.FileMetadata.SetCreatedModifiedWithDatabaseValue(header.FileMetadata.Created, modifiedTime);
                }


                await PublishFileChangedAsync(file, header, odinContext, ignoreFeedDistribution: true, ignoreReactionPreviewCalculation: true);
            }
            catch (OdinSecurityException)
            {
                throw;
            }
            catch (OdinClientException)
            {
                throw;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error occured");
            }

            return success;
        }


        /// <param name="changedByPeer">A peer's change: see <see cref="FileMetadata.TransitUpdated"/></param>
        public async Task UpdateActiveFileHeader(InternalDriveFileId targetFile, ServerFileHeader header, IOdinContext odinContext,
            bool raiseEvent = false, bool changedByPeer = false)
        {
            await AssertDriveIsNotArchived(targetFile.DriveId, odinContext);
            await UpdateActiveFileHeaderInternal(targetFile, header, odinContext, raiseEvent, changedByPeer);
        }


        public async Task<(bool success, List<PayloadDescriptor> uploadedPayloads)> UpdateBatchAsync(InternalDriveFileId originFile,
            InternalDriveFileId targetFile,
            BatchUpdateManifest manifest,
            IOdinContext odinContext,
            WriteSecondDatabaseRowBase markComplete,
            StagingArea sourceArea,
            bool changedByPeer = false)
        {
            bool success = false;

            await AssertDriveIsNotArchived(targetFile.DriveId, odinContext);
            await AssertCanWriteToDrive(targetFile.DriveId, odinContext);

            // Before any payload is copied: a tombstone has no payload list, and OverwriteMetadataInternal's
            // own state check runs only after the copy (#1904)
            var existingHeader = await ReadHeaderAtVersionAsync(() => GetServerFileHeaderInternal(targetFile, odinContext, confirmAMiss: true),
                manifest.FileMetadata?.VersionTag, AssertActiveForUpdate);

            // A member's update keeping a shared file's key becomes the file's own key header with the new IV
            manifest.KeyHeader = ZkDriveFiles.KeepFileKey(existingHeader, manifest.KeyHeader);

            // By value: the stored header and the manifest never share an instance, so a reference compare refused
            // every file with a data source (#2108)
            AssertSameDataSource(existingHeader, manifest.FileMetadata);
            if ((manifest.PayloadInstruction ?? []).Any(op => op.OperationType == PayloadUpdateOperationType.AppendOrOverwrite))
            {
                AssertPayloadsAreStoredHere(existingHeader);
            }

            // First prepare by copying everything needed
            var (header, copiedPayloads, zombies, committedPayloads) = await UpdateBatchCopyFilesAsync(originFile, targetFile,
                existingHeader, manifest, odinContext, sourceArea);
            try
            {
                await AssertPayloadsExistOnFileSystemAsync(header);
                await using (var tx = await db.BeginStackedTransactionAsync())
                {
                    // Now commit the file header to the database and the inbox record in one transaction
                    await OverwriteMetadataInternal(manifest.KeyHeader, header, manifest.FileMetadata,
                        manifest.ServerMetadata, odinContext, manifest.NewVersionTag, changedByPeer);

                    _logger.LogDebug("{method} -> markComplete {message}",
                        nameof(UpdateBatchAsync),
                        markComplete == null ? "is not configured" : "will be called");

                    if (markComplete != null)
                    {
                        int n = await markComplete.ExecuteAsync();
                        if (n != 1)
                            throw new OdinSystemException("Hum, unable to mark the inbox record as completed, aborting");
                    }

                    tx.Commit();
                    success = true;
                    // After success has been set to true we really should return TRUE.
                    // If an exception occurs it will be caught in the exception handler of
                    // e.g. the Inbox, which will then likely mark the inbox item for "try again",
                    // which will then fail because the inbox item is gone. Which is not terrible,
                    // but it's better not to get in that situation :-) 
                }

                // And publish the event
                await PublishFileChangedAsync(targetFile, header, odinContext);
            }
            finally
            {
                var drive = await DriveManager.GetDriveAsync(targetFile.DriveId);
                if (success)
                {
                    // The payloads the update replaced or deleted
                    await longTermStorageManager.TryHardDeletePayloadsOf(drive, existingHeader.FileMetadata, zombies);
                }
                else
                {
                    // clean up the newly copied payloads since we failed to update the header; the committed header is
                    // unchanged, so anything sharing a stored object with it must be left alone
                    await longTermStorageManager.TryHardDeleteCopiedPayloads(drive, targetFile.FileId,
                        PayloadStorage.ExcludeStillLive(copiedPayloads, committedPayloads));
                }
            }

            // No need to return success, if we are here, it is true
            return (success, copiedPayloads);
        }


        private async Task TryPublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification
        {
            if (notification is IDriveNotification { ServerFileHeader: not null } driveNotification)
            {
                // The write's response answers the time of the request's last own change to the file
                driveNotification.OdinContext?.OwnWrites?.Record(driveNotification.File,
                    driveNotification.ServerFileHeader.FileMetadata.Updated);
            }

            try
            {
                await mediator.Publish(notification, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to Publish() notification");
            }
        }


        private async Task<(ServerFileHeader success, List<PayloadDescriptor> copiedPayloads, List<PayloadDescriptor> zombies,
                List<PayloadDescriptor> committedPayloads)>
            UpdateBatchCopyFilesAsync(InternalDriveFileId originFile,
                InternalDriveFileId targetFile, ServerFileHeader existingHeader, BatchUpdateManifest manifest,
                IOdinContext odinContext, StagingArea sourceArea)
        {
            List<PayloadDescriptor> copiedPayloads = new();
            List<PayloadDescriptor> committedPayloads = [];

            List<PayloadDescriptor> DeleteFileReferencesFromHeader(ServerFileHeader existingHeader1)
            {
                var zombies = new List<PayloadDescriptor>();

                var instructions = manifest.PayloadInstruction ?? [];

                // Delete operations are for existing payloads, so we need to update the existing header
                foreach (var op in instructions.Where(op => op.OperationType == PayloadUpdateOperationType.DeletePayload))
                {
                    var descriptor = existingHeader1.FileMetadata.GetPayloadDescriptor(op.Key);
                    if (descriptor != null)
                    {
                        existingHeader1.FileMetadata.Payloads.RemoveAll(pk => pk.KeyEquals(op.Key));
                        zombies.Add(descriptor);
                    }
                }

                return zombies;
            }

            async Task<List<PayloadDescriptor>> ProcessAppendOrOverwrite(StorageDrive storageDrive, ServerFileHeader serverFileHeader)
            {
                var zombies = new List<PayloadDescriptor>();

                var instructions = manifest.PayloadInstruction ?? [];
                foreach (var op in instructions.Where(op => op.OperationType == PayloadUpdateOperationType.AppendOrOverwrite))
                {
                    // Here look at the incoming payloads because we're adding a new one or overwriting
                    var descriptor = manifest.FileMetadata.GetPayloadDescriptor(op.Key, true, $"Could not find payload " +
                        $"with key {op.Key} in FileMetadata to " +
                        $"perform operation {op.OperationType}");

                    // keep a list of payloads that would have been uploaded for the append or overwrite operation
                    copiedPayloads.Add(descriptor);

                    //
                    // Upsert the descriptor in the existing header
                    //
                    var idx = serverFileHeader.FileMetadata.Payloads.FindIndex(p => p.KeyEquals(op.Key));

                    if (idx == -1)
                    {
                        // item was new (appended)
                        serverFileHeader.FileMetadata.Payloads.Add(descriptor);
                    }
                    else
                    {
                        // payload was overwritten so this means we need to
                        // mark the old one as a zombie
                        zombies.Add(serverFileHeader.FileMetadata.Payloads[idx]);
                        serverFileHeader.FileMetadata.Payloads[idx] = descriptor;
                    }
                }

                // Copy all payload from the temp folder to the long term folder
                await CopyPayloadsAndThumbnailsToLongTermStorage(originFile, targetFile, copiedPayloads, storageDrive, sourceArea,
                    committedPayloads);

                return zombies;
            }

            OdinValidationUtils.AssertNotEmptyGuid(manifest.NewVersionTag, nameof(manifest.NewVersionTag));
            var metadata = manifest.FileMetadata;
            metadata?.Validate(odinContext.Tenant);

            //
            // Validations
            //
            if (metadata != null)
            {
                AssertSameEncryption(existingHeader, metadata);
            }

            // Before any payload is copied.  The AES keys are compared only where the server opens both: a client-locked key
            // header can't be opened, a sealed update over its sender's converted copy included
            ZkDriveFiles.AssertFitsUpdate(existingHeader, manifest.KeyHeader, odinContext);
            if (existingHeader.FileMetadata.IsEncrypted && manifest.KeyHeader is not ClientLockedKeyHeader)
            {
                var existingKeyHeader = DriveFileUtility.OpenWithStorageKey(existingHeader, odinContext);

                if (!ByteArrayUtil.EquiByteArrayCompare(manifest.KeyHeader.AesKey.GetKey(), existingKeyHeader.AesKey.GetKey()))
                {
                    throw new OdinClientException("When updating an encrypted file, the AES key must match the existing key. " +
                                                  "Changing the AES key can invalidate existing encrypted payloads.  " +
                                                  "If you need to rotate keys, re-upload the file instead.",
                        OdinClientErrorCode.InvalidKeyHeader);
                }

                KeyHeader.AssertIvRotated(manifest.KeyHeader.Iv, existingKeyHeader.Iv);
            }

            //
            // For the payloads, we have two sources and one set of operations
            // 1. manifest.FileMetadata.Payloads - indicates the payloads uploaded by the client for this batch update
            // 2. existingHeader.FileMetadata.Payloads - indicates the payload descriptors in current state on the server
            // 3. manifest.PayloadInstruction - this indicates what to do with the payloads on the file

            // now - each PayloadInstruction needs to be applied
            // to delete a payload, remove from disk and remove from the existingHeader.FileMetadata.Payloads
            // to add or append a payload, save on disk then upsert the value in existingHeader.FileMetadata.Payloads
            // 
            // Note: I have separated the payload instructions for readability
            // 

            var drive = await DriveManager.GetDriveAsync(targetFile.DriveId);
            var zombies = new List<PayloadDescriptor>();

            // ProcessAppendOrOverwrite upserts descriptors into existingHeader before copying any bytes, so snapshot
            // what the committed header referenced first. Both the mid-copy rollback and the caller's
            // failure branch need it to tell a genuine orphan from a live object.
            committedPayloads = existingHeader.FileMetadata.Payloads?.ToList() ?? [];

            zombies.AddRange(await ProcessAppendOrOverwrite(drive, existingHeader));
            zombies.AddRange(DeleteFileReferencesFromHeader(existingHeader));

            // At this point we have now copied all the files successfully and return
            // the payloads that must be cleaned up. The caller can now do its DB
            // stuff and then call cleanup.
            // Never hand back a zombie that shares its stored object (Key + Uid) with a payload the resulting
            // header still points at; deleting it would destroy live bytes rather than a previous version.
            var deletableZombies = PayloadStorage.ExcludeStillLive(zombies, existingHeader.FileMetadata.Payloads);

            return (existingHeader, copiedPayloads, deletableZombies, committedPayloads);
        }


        /// <summary>
        /// Sets only <see cref="AppFileMetaData.ArchivalStatus"/> and leaves the rest of the header as it is, so the
        /// caller needs neither the key header nor the content. The write is conditional on
        /// <paramref name="expectedVersionTag"/> (4160 when stale) and, like any header write, gives the file a new
        /// version tag and moves its modified time. A file already at that status is left alone. Returns the file's
        /// version tag and modified time afterwards. A file the caller may not see answers 4106, as a query would
        /// leave it out.
        /// </summary>
        public async Task<(Guid VersionTag, WriteTimes Times)> UpdateArchivalStatus(InternalDriveFileId file,
            Guid expectedVersionTag, int archivalStatus, IOdinContext odinContext)
        {
            OdinValidationUtils.AssertIsTrue(file.IsValid(), "file is invalid");

            var header = await GetActiveHeaderAtVersionAsync(file, expectedVersionTag, odinContext);
            if (header.FileMetadata.AppData.ArchivalStatus == archivalStatus)
            {
                // Nothing to change: no new version tag, and modified (a client's "removed at") stays put
                return (header.FileMetadata.VersionTag.GetValueOrDefault(),
                    new WriteTimes(header.FileMetadata.Updated, DriveFileUtility.VersionUpdatedOf(header.FileMetadata)));
            }

            header.FileMetadata.AppData.ArchivalStatus = archivalStatus;
            // sets the new VersionTag and Updated on the header
            await WriteFileHeaderInternal(header, odinContext, CarrySendersWrite(header));

            await PublishFileChangedAsync(file, header, odinContext);

            return (header.FileMetadata.VersionTag.GetValueOrDefault(), WriteTimes.Of(file, header.FileMetadata, odinContext));
        }

        /// <summary>
        /// A key holder's transform of deposits into the drive's own key headers (docs/zero-knowledge-drives.md): each
        /// file's sealed key header is replaced by the zkDrive one sent, locking the same file key under the same IV
        /// (<see cref="ZkDriveFiles.TransformedKeyHeader"/>), if the file is still at the version tag the caller read.
        /// Nothing else changes: not the version tag, not modified, and no file-changed event, so no reader re-fetches,
        /// every writer's cached version tag stays valid, and a deposit's sender may still change it with a sealed key
        /// header, or delete it (<see cref="ZkDriveFiles.AssertMayReplace"/>).  One result per file, in
        /// request order; a file's client error is its result, never the request's.
        /// </summary>
        public async Task<List<KeyHeaderTransformResult>> TransformKeyHeadersAsync(Guid driveId,
            IReadOnlyList<KeyHeaderTransform> files, IOdinContext odinContext)
        {
            var drive = await DriveManager.GetDriveAsync(driveId, failIfInvalid: true);
            ZkDriveFiles.AssertCallerMayTransform(drive, odinContext);

            var results = new KeyHeaderTransformResult[files.Count];
            var transformed = new List<(Guid FileId, Guid VersionTag, string EncryptedKeyHeader)>();
            for (var i = 0; i < files.Count; i++)
            {
                var f = files[i];
                try
                {
                    var header = await GetActiveHeaderAtVersionAsync(new InternalDriveFileId(driveId, f.FileId), f.VersionTag, odinContext);
                    var keyHeader = ZkDriveFiles.TransformedKeyHeader(header.EncryptedKeyHeader, f.KeyHeader);
                    transformed.Add((f.FileId, f.VersionTag, OdinSystemSerializer.Serialize(keyHeader)));
                    results[i] = new KeyHeaderTransformResult(f.FileId, keyHeader, null);
                }
                catch (OdinClientException e)
                {
                    results[i] = new KeyHeaderTransformResult(f.FileId, null, e.ErrorCode);
                }
            }

            if (transformed.Count == 0)
            {
                return results.ToList();
            }

            // A file that moved on or went since it was read: 0 rows, answered as a stale version tag
            var moved = (await longTermStorageManager.SaveKeyHeadersKeepingVersionTagAsync(driveId, transformed)).ToHashSet();
            return results.Select(r => moved.Contains(r.FileId)
                ? new KeyHeaderTransformResult(r.FileId, null, OdinClientErrorCode.VersionTagMismatch)
                : r).ToList();
        }

        /// <summary>
        /// On a Server Share drive, the deposits among <paramref name="headers"/> the caller's request can open become the
        /// server's own files (<see cref="Deposits.ConvertedOnServerShare"/>): each key header written alone, at the version
        /// tag read, keeping it and modified, and set on the header in hand, so the read rule and what the caller gets treat
        /// it as any file (docs/server-share-sealed-arrivals-plan.md).  A file that moved on since it was read isn't written,
        /// but its header in hand is still opened, being the version read.  Asked where a read loads headers, before the read
        /// rule; not for an expired file, which no read serves.  An archived drive too: its owner still reads it.
        /// </summary>
        public async Task ConvertDepositsAsync(StorageDrive drive, IEnumerable<ServerFileHeader> headers, IOdinContext odinContext)
        {
            if (drive?.ServerOpensDeposits != true)
            {
                return;
            }

            var converted = Deposits.ConvertedOnServerShare(drive, headers.Where(h => !IsExpired(h)), odinContext);
            if (converted.Count == 0)
            {
                return;
            }

            await longTermStorageManager.SaveKeyHeadersKeepingVersionTagAsync(drive.Id,
                converted.Select(c => (c.Header.FileMetadata.File.FileId, c.Header.FileMetadata.VersionTag.GetValueOrDefault(),
                    OdinSystemSerializer.Serialize(c.KeyHeader))).ToList());
            foreach (var c in converted)
            {
                c.Header.EncryptedKeyHeader = c.KeyHeader;
            }
        }

        /// <summary>
        /// The header a batch write changes, refused per file with the codes the batches report: 4106 when it doesn't
        /// exist or the caller may not see it, as a query would leave it out; 4002 when it isn't active; 4160 when it isn't
        /// at <paramref name="expectedVersionTag"/>, checked here for a clear answer, as the write checks it again against
        /// the row.
        /// </summary>
        private async Task<ServerFileHeader> GetActiveHeaderAtVersionAsync(InternalDriveFileId file, Guid expectedVersionTag,
            IOdinContext odinContext)
        {
            return await ReadHeaderAtVersionAsync(() => GetServerFileHeaderForWriting(file, odinContext, aclDeniedAsMissing: true),
                expectedVersionTag, AssertActiveForUpdate);
        }

        /// <summary>
        /// The modified time a write's response answers: the later of the time its header write returned and the
        /// request's own changes since (see <see cref="RequestOwnWrites"/>)
        /// </summary>
        public static UnixTimeUtc UpdatedAfterOwnWrites(InternalDriveFileId file, UnixTimeUtc written, IOdinContext odinContext) =>
            odinContext.OwnWrites?.UpdatedAfter(file, written) ?? written;

        public async Task<UpdateLocalMetadataResult> UpdateLocalMetadataTags(InternalDriveFileId file,
            Guid targetVersionTag,
            List<Guid> newTags,
            IOdinContext odinContext)
        {
            OdinValidationUtils.AssertIsTrue(file.IsValid(), "file is invalid");
            OdinValidationUtils.AssertIsTrue(newTags.Count <= LocalAppMetadata.MaxTagCount,
                $"max local tags is {LocalAppMetadata.MaxTagCount}");

            var header = await GetServerFileHeaderForWriting(file, odinContext);
            if (null == header)
            {
                throw new OdinClientException("Cannot update local app data for non-existent file", OdinClientErrorCode.InvalidFile);
            }

            var newVersionTag = DriveFileUtility.CreateVersionTag();
            await longTermStorageManager.SaveLocalMetadataTagsAsync(file,
                WithLocalTags(header.FileMetadata.LocalAppData, targetVersionTag, newTags), newVersionTag);

            var updatedHeader = await GetServerFileHeaderForWriting(file, odinContext);
            await PublishFileChangedAsync(file, updatedHeader, odinContext);

            return new UpdateLocalMetadataResult()
            {
                NewLocalVersionTag = newVersionTag
            };
        }

        /// <summary>
        /// How often <see cref="ChangeLocalTagsAsync"/> without a local version tag reads and writes again when another
        /// write to the file's local data gets in between: each lost attempt means another write went through, so this
        /// many writers at once all get theirs in
        /// </summary>
        private const int LocalTagChangeAttempts = 5;

        /// <summary>
        /// Adds <paramref name="add"/> to the file's local tags and takes <paramref name="remove"/> out, keeping the rest of
        /// its local data.  With <paramref name="expectedLocalVersionTag"/> the change is made only at that local version
        /// (Guid.Empty for a file whose local data was never written), else versionTagMismatch; without it, on top of
        /// the tags the file has, read and written again when another local write gets in between.  A change that leaves the
        /// tags as they are writes nothing: the local version tag and modified stay.  Any file state, as
        /// <see cref="UpdateLocalMetadataTags"/>: local tags outlive a soft delete.  A file missing or hidden from the caller
        /// is fileNotFound, as a query would leave it out.
        /// </summary>
        public async Task<(Guid LocalVersionTag, UnixTimeUtc Updated)> ChangeLocalTagsAsync(InternalDriveFileId file,
            Guid? expectedLocalVersionTag, IReadOnlyCollection<Guid> add, IReadOnlyCollection<Guid> remove, IOdinContext odinContext)
        {
            OdinValidationUtils.AssertIsTrue(file.IsValid(), "file is invalid");

            for (var attempt = 1;; attempt++)
            {
                var header = await GetServerFileHeaderForWriting(file, odinContext, aclDeniedAsMissing: true)
                             ?? throw new OdinClientException("No such file", OdinClientErrorCode.FileNotFound);
                var local = header.FileMetadata.LocalAppData;
                var localVersionTag = local?.VersionTag ?? Guid.Empty;
                if (expectedLocalVersionTag.HasValue && expectedLocalVersionTag != localVersionTag)
                {
                    throw new OdinClientException($"Mismatching version tag {expectedLocalVersionTag}", OdinClientErrorCode.VersionTagMismatch);
                }

                List<Guid> oldTags = local?.Tags ?? [];
                var tags = oldTags.Union(add).Except(remove).ToList();
                if (tags.ToHashSet().SetEquals(oldTags))
                {
                    return (localVersionTag, UpdatedAfterOwnWrites(file, header.FileMetadata.Updated, odinContext));
                }

                OdinValidationUtils.AssertIsTrue(tags.Count <= LocalAppMetadata.MaxTagCount,
                    $"max local tags is {LocalAppMetadata.MaxTagCount}");

                var newVersionTag = DriveFileUtility.CreateVersionTag();
                try
                {
                    await longTermStorageManager.SaveLocalMetadataTagsAsync(file, WithLocalTags(local, localVersionTag, tags), newVersionTag);
                }
                catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.VersionTagMismatch &&
                                                    !expectedLocalVersionTag.HasValue && attempt < LocalTagChangeAttempts)
                {
                    // The winner's cache eviction runs after its commit (and on other nodes later still): a re-read at
                    // once can find its old header and lose to no one
                    await Task.Delay(TimeSpan.FromMilliseconds(10 * attempt));
                    continue;
                }

                // Hard deleted, or hidden from the caller, since the write: answered as the first read would
                var updatedHeader = await GetServerFileHeaderForWriting(file, odinContext, aclDeniedAsMissing: true)
                                    ?? throw new OdinClientException("No such file", OdinClientErrorCode.FileNotFound);
                // Local data never leaves the identity and is in no reaction preview: a feed, a channel's members or a
                // comment's post have nothing to receive
                await PublishFileChangedAsync(file, updatedHeader, odinContext, ignoreFeedDistribution: true,
                    ignoreReactionPreviewCalculation: true);
                return (newVersionTag, UpdatedAfterOwnWrites(file, updatedHeader.FileMetadata.Updated, odinContext));
            }
        }

        /// <summary>
        /// <paramref name="local"/> with <paramref name="tags"/> as its tags, to be written at <paramref name="versionTag"/>
        /// </summary>
        private static LocalAppMetadata WithLocalTags(LocalAppMetadata local, Guid versionTag, List<Guid> tags) => new()
        {
            Iv = local?.Iv,
            VersionTag = versionTag,
            Content = local?.Content,
            Tags = tags,
            ReadTime = local?.ReadTime,
            LocalReactions = local?.LocalReactions,
        };

        public async Task<UpdateLocalMetadataResult> UpdateLocalMetadataContent(InternalDriveFileId file, Guid targetVersionTag,
            byte[] initVector,
            string newContent,
            IOdinContext odinContext)
        {
            OdinValidationUtils.AssertIsTrue(file.IsValid(), "file is invalid");
            // DriveFileUtility.AssertValidLocalAppContentLength(newContent); REPLACED WITH mergedMetadata.Validate();

            var header = await GetServerFileHeaderForWriting(file, odinContext);
            if (null == header)
            {
                throw new OdinClientException("Cannot update local app data for non-existent file", OdinClientErrorCode.InvalidFile);
            }

            if (header.FileMetadata.IsEncrypted && !ByteArrayUtil.IsStrongKey(initVector))
            {
                throw new OdinClientException("A string IV is required when the target file is encrypted");
            }

            var newVersionTag = DriveFileUtility.CreateVersionTag();

            var mergedMetadata = new LocalAppMetadata
            {
                VersionTag = targetVersionTag,
                Iv = initVector,
                Content = newContent,
                Tags = header.FileMetadata.LocalAppData?.Tags ?? [],
                ReadTime = header.FileMetadata.LocalAppData?.ReadTime,
                LocalReactions = header.FileMetadata.LocalAppData?.LocalReactions,
            };

            mergedMetadata.Validate();

            await longTermStorageManager.SaveLocalMetadataAsync(file, mergedMetadata, newVersionTag);

            var updatedHeader = await GetServerFileHeaderForWriting(file, odinContext);
            await PublishFileChangedAsync(file, updatedHeader, odinContext);

            return new UpdateLocalMetadataResult()
            {
                NewLocalVersionTag = newVersionTag
            };
        }

        /// <remarks>
        /// Calls for one file can race (#1724): each reads the header, one saves, and the others' saves then name a local
        /// version that is gone.  A loser reads the header again and judges it afresh: a read time already at or past its
        /// own means there is nothing left to do; one behind it is written again.  A lost round means another local-metadata
        /// write landed (a read time, reactions, tags, content), so the rounds run out only under sustained contention.
        /// </remarks>
        public async Task<bool> UpdateLocalReadTime(InternalDriveFileId file, IOdinContext odinContext, UnixTimeUtc? timestamp = null)
        {
            OdinValidationUtils.AssertIsTrue(file.IsValid(), "file is invalid");

            var now = UnixTimeUtc.Now();
            var effectiveReadTime = timestamp.HasValue
                ? (timestamp.Value < now ? timestamp.Value : now)
                : now;

            for (var attempt = 1; ; attempt++)
            {
                // Also asserts the drive isn't archived and the caller may write to it
                var header = await ReadHeaderAsync(() => GetServerFileHeaderForWriting(file, odinContext), pastTheCache: attempt > 1);
                if (null == header)
                {
                    throw new OdinClientException("Cannot update local app data for non-existent file", OdinClientErrorCode.InvalidFile);
                }

                var existingLocalAppData = header.FileMetadata.LocalAppData;

                // Already read: with no timestamp, any read time will do; with one, a time at or past it
                if (existingLocalAppData?.ReadTime is { } readTime && (!timestamp.HasValue || readTime >= effectiveReadTime))
                {
                    return false;
                }

                var newVersionTag = DriveFileUtility.CreateVersionTag();
                var mergedMetadata = new LocalAppMetadata
                {
                    VersionTag = existingLocalAppData?.VersionTag ?? Guid.Empty,
                    Iv = existingLocalAppData?.Iv,
                    Content = existingLocalAppData?.Content,
                    Tags = existingLocalAppData?.Tags ?? [],
                    ReadTime = effectiveReadTime,
                    LocalReactions = existingLocalAppData?.LocalReactions,
                };

                mergedMetadata.Validate();

                try
                {
                    await longTermStorageManager.SaveLocalMetadataAsync(file, mergedMetadata, newVersionTag);
                    break;
                }
                catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.VersionTagMismatch && attempt < RacingWriteAttempts)
                {
                    _logger.LogDebug("Local read time for file {file} raced another write; reading it again", file);
                }
            }

            try
            {
                var updatedHeader = await GetServerFileHeaderForWriting(file, odinContext);
                await PublishFileChangedAsync(file, updatedHeader, odinContext);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Failed to send DriveFileChangedNotification");
            }

            return true;
        }

        /// <summary>
        /// How often a write without a version reads the file again after another write landed in between: each lost
        /// round means another writer, so this bounds the writers racing at once, not time
        /// </summary>
        private const int RacingWriteAttempts = 10;

        /// <summary>
        /// The header a write rebuilds, at the tag the write is conditional on (none, no check): a read at another is read
        /// again past the cache, which may lag (#2093), and then refused with 4160; none is read again too, when a tag is given,
        /// as a stale share or ACL row can hide the file.  When the two reads differ, the drive's cached entries are dropped,
        /// so a refused write leaves no stale header for later reads; a write that goes ahead drops them again itself.
        /// <paramref name="read"/> confirms a missing row itself (#2323).  <paramref name="assertFirst"/> runs before.
        /// </summary>
        private async Task<ServerFileHeader> ReadHeaderAtVersionAsync(Func<Task<ServerFileHeader>> read, Guid? expectedVersionTag,
            Action<ServerFileHeader> assertFirst = null)
        {
            var header = await read();
            if (expectedVersionTag.HasValue && header?.FileMetadata.VersionTag != expectedVersionTag)
            {
                var cached = header;
                header = await ReadHeaderAsync(read, pastTheCache: true);
                if (header?.FileMetadata.VersionTag != cached?.FileMetadata.VersionTag)
                {
                    await db.DriveMainIndexCached.InvalidateDriveAsync((header ?? cached).FileMetadata.File.DriveId);
                }
            }

            assertFirst?.Invoke(header);
            AssertVersionTagMatches(header, expectedVersionTag);
            return header;
        }

        /// <summary>
        /// <paramref name="read"/>, past the cache when <paramref name="pastTheCache"/>: for the retry of a write that lost to
        /// another, since the cache may still hold the version that was refused.  Without a transaction, which would take the
        /// identity's writer lock for a read; a deposit the read converts takes its own.
        /// </summary>
        private static async Task<ServerFileHeader> ReadHeaderAsync(Func<Task<ServerFileHeader>> read, bool pastTheCache)
        {
            using (pastTheCache ? ReadPastCache.Begin() : null)
            {
                return await read();
            }
        }

        public async Task UpdateLocalReactionsAsync(InternalDriveFileId file, List<string> localReactions,
            IOdinContext odinContext)
        {
            OdinValidationUtils.AssertIsTrue(file.IsValid(), "file is invalid");

            var header = await GetServerFileHeaderForWriting(file, odinContext);
            if (null == header)
            {
                return;
            }

            var existingLocalAppData = header.FileMetadata.LocalAppData;

            var newVersionTag = DriveFileUtility.CreateVersionTag();
            var mergedMetadata = new LocalAppMetadata
            {
                VersionTag = existingLocalAppData?.VersionTag ?? Guid.Empty,
                Iv = existingLocalAppData?.Iv,
                Content = existingLocalAppData?.Content,
                Tags = existingLocalAppData?.Tags ?? [],
                ReadTime = existingLocalAppData?.ReadTime,
                LocalReactions = localReactions,
            };

            mergedMetadata.Validate();

            await longTermStorageManager.SaveLocalMetadataAsync(file, mergedMetadata, newVersionTag);

            try
            {
                var updatedHeader = await GetServerFileHeaderForWriting(file, odinContext);
                // localReactions is only written in the group-reaction flow, which also raises
                // a ReactionPreviewUpdatedNotification (now a fileModified) carrying the full
                // fresh header. Suppress this redundant WS broadcast so a reaction sends the
                // header once; the MediatR event still fires for cache/feed handlers.
                await PublishFileChangedAsync(file, updatedHeader, odinContext, ignoreWebSocketNotification: true);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Failed to send DriveFileChangedNotification for local reactions update");
            }
        }

        public async Task CleanupUploadTemporaryFiles(InternalDriveFileId file, List<PayloadDescriptor> descriptors,
            IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            if (await CanWriteToDrive(file.DriveId, odinContext))
            {
                await uploadStorageManager.CleanupUploadFiles(file, descriptors);
            }
        }

        // TODO:INBOX Both producers are migrated (peer-transfer and feed both carry metadata on the inbox row),
        // so nothing new is written to the folder. Delete once the folder is drained: no pre-upgrade items remain
        // in any inbox (every TransferInboxItem carries a non-null FileMetadata, so
        // PeerInboxProcessor.ResolveInboxSourceArea never returns StagingArea.Inbox). At that point the whole
        // legacy inbox-folder path is dead and can go together: StagingArea.Inbox, WriteInboxStream,
        // InboxStorageManager, InboxFileStore, the inbox path helpers, and this wrapper.
        public async Task CleanupInboxTemporaryFiles(InternalDriveFileId file, IOdinContext odinContext)
        {
            await AssertDriveIsNotArchived(file.DriveId, odinContext);
            if (await CanWriteToDrive(file.DriveId, odinContext))
            {
                await inboxStorageManager.CleanupInboxFiles(file);
            }
        }

        /// <summary>
        /// Deletes long-term payload/thumbnail files that the peer receive path streamed directly under the
        /// incoming fileId for an inbox item that is now being abandoned (failed permanently) without ever
        /// committing a header. This prevents leaks introduced by writing inbox-routed payloads straight to
        /// long-term storage instead of the inbox folder.
        /// </summary>
        /// <remarks>
        /// Only call this on the give-up path. A successfully committed new file keeps the SAME (incoming) fileId, so
        /// deleting its payloads here would destroy live data; the success path must not invoke this.
        /// <paramref name="directlyWrittenPayloads"/> is the inbox row's payload descriptors; it is empty/null for
        /// legacy items whose payloads lived in the inbox folder, making this a no-op for them.
        /// </remarks>
        public async Task CleanupAbandonedLongTermPayloads(InternalDriveFileId incomingFile,
            List<PayloadDescriptor> directlyWrittenPayloads, IOdinContext odinContext)
        {
            if (directlyWrittenPayloads == null || directlyWrittenPayloads.Count == 0)
            {
                return;
            }

            await AssertDriveIsNotArchived(incomingFile.DriveId, odinContext);
            if (!await CanWriteToDrive(incomingFile.DriveId, odinContext))
            {
                return;
            }

            var drive = await DriveManager.GetDriveAsync(incomingFile.DriveId);

            // Only delete payloads still present. A failure that occurred during/after CommitNewFile/OverwriteFile
            // already removed them in those methods' cleanup; re-deleting would log spurious "does not exist"
            // errors. We only need to catch the pre-commit failures where the directly-written payloads remain.
            var stillPresent = new List<PayloadDescriptor>();
            foreach (var descriptor in directlyWrittenPayloads)
            {
                if (await longTermStorageManager.PayloadExistsOnDiskAsync(drive, incomingFile.FileId, descriptor))
                {
                    stillPresent.Add(descriptor);
                }
            }

            if (stillPresent.Count > 0)
            {
                await longTermStorageManager.TryHardDeleteCopiedPayloads(drive, incomingFile.FileId, stillPresent);
            }
        }

        /// <summary>
        /// Sums the number of bytes spent
        /// for each payload, for each payload's thumbs,
        /// If payloads are remote the result is zero.
        /// </summary>
        /// <returns>Number of bytes used by payloads and thumbs (zero if remote)</returns>
        public static (long payloadBytes, long thumbBytes) PayloadByteCount(ServerFileHeader header)
        {
            long payloadDiskUsage = 0;
            long thumbnailDiskUsage = 0;

            if (!header.FileMetadata.PayloadsAreRemote)
            {
                payloadDiskUsage = header.FileMetadata.Payloads?.Sum(p => p.BytesWritten) ?? 0;

                thumbnailDiskUsage = header.FileMetadata.Payloads?
                    .SelectMany(p => p.Thumbnails ?? new List<ThumbnailDescriptor>())
                    .Sum(pp => pp.BytesWritten) ?? 0;
            }

            return (payloadDiskUsage, thumbnailDiskUsage);
        }

        /// <param name="newFile">Only <see cref="WriteNewFileHeader"/>'s: every other write changes a stored file, and is
        /// written only over its row as read, so a file hard-deleted meanwhile isn't recreated (#1963)</param>
        private async Task WriteFileHeaderInternal(ServerFileHeader header, IOdinContext odinContext, Guid? useThisVersionTag = null,
            bool newFile = false)
        {
            // Note: these validations here are just-in-case checks; however at this point many
            // other operations will have occured, so these checks also exist in the upload validation

            header.Validate(odinContext);

            var drive = await DriveManager.GetDriveAsync(header.FileMetadata.File.DriveId);
            await AssertMemberMayWriteAsync(drive, header, odinContext);

            // SaveFileHeader updates the Created / Updated fields in the header.FileMetadata
            await longTermStorageManager.SaveFileHeader(drive, header, useThisVersionTag, newFile);
        }

        /// <summary>
        /// On a Private Share drive an outside caller writes through their share rows, for a file and a comment alike
        /// (docs/file-access.md, "A share row narrows its circle's grant").  Asked where every header is written, and by a
        /// hard delete, which writes none, so no path that changes a shared file skips it: a member's peer write, and a
        /// member calling the owner's own routes with a YouAuth token, which carries their circles' drive grants
        /// (<c>CircleNetworkService.TryCreateConnectedYouAuthContextAsync</c>).  Owner callers and the System hold the drive.
        /// </summary>
        private async Task AssertMemberMayWriteAsync(StorageDrive drive, ServerFileHeader header, IOdinContext odinContext)
        {
            if (!SelectiveShareDrives.RowsDecideFor(drive, odinContext.Caller))
            {
                return;
            }

            var stored = await longTermStorageManager.GetServerFileHeader(drive, header.FileMetadata.File.FileId, GetFileSystemType());
            if (GetFileSystemType() == FileSystemType.Comment)
            {
                await AssertMayWriteSharedCommentAsync(drive, header, stored, odinContext);
            }
            else if (stored != null)
            {
                await AssertMayWriteStoredFileAsync(drive, stored, odinContext);
            }

            // A new file needs drive Write alone, as on any drive, which every write path has asked by now; it lands
            // owner-only unless it carries the writer's shares
        }

        /// <summary>
        /// An outside caller writes <paramref name="stored"/> on a Private Share drive: its original sender while it has no
        /// share, otherwise through a live share with <c>Write</c> on it (docs/file-access.md, "Changing a file you sent").
        /// </summary>
        private Task AssertMayWriteStoredFileAsync(StorageDrive drive, ServerFileHeader stored, IOdinContext odinContext,
            CallerShares shares = null) =>
            AssertSenderOrShareMayWriteAsync(drive, stored,
                SendersOwnFile.SenderOf(odinContext, stored.FileMetadata.File), odinContext, shares);

        /// <summary>
        /// <paramref name="sender"/>, when the file's, writes it while it has no share; anyone else, or the sender once it
        /// has one, through a live share with <c>Write</c> on it (docs/file-access.md, "Changing a file you sent").
        /// </summary>
        /// <remarks>
        /// A member edits or deletes the file through a live share with <c>Write</c> on it, which asks drive <c>Write</c> too
        /// (<see cref="IDriveAclAuthorizationService.CallerMayAsync"/>); <paramref name="shares"/>, when given, are the
        /// caller's rows for it, already read.
        /// </remarks>
        private async Task AssertSenderOrShareMayWriteAsync(StorageDrive drive, ServerFileHeader stored, OdinId? sender,
            IOdinContext odinContext, CallerShares shares = null)
        {
            if (sender is { } s && SharedSecretEncryptedFileHeader.IsOriginalSender(stored.FileMetadata.SenderOdinId, s) &&
                await SenderMayChangeAsync(drive, stored))
            {
                return;
            }

            await driveAclAuthorizationService.AssertCallerMayAsync(drive, stored, DrivePermission.Write, odinContext, shares);
        }

        /// <summary>
        /// On a Private Share drive an outside caller writes only their own comment, on a file shared with them with
        /// <c>Comment</c>, which the comment's group names, and which they may read: adding, editing and deleting it
        /// alike, as well as drive <c>Comment</c> (docs/file-access.md, "A share row narrows its circle's grant").
        /// </summary>
        private async Task AssertMayWriteSharedCommentAsync(StorageDrive drive, ServerFileHeader header, ServerFileHeader stored,
            IOdinContext odinContext)
        {
            var caller = odinContext.GetCallerOdinIdOrFail();
            var metadata = header.FileMetadata;
            if (!SharedSecretEncryptedFileHeader.IsOriginalSender(metadata.SenderOdinId, caller) ||
                (stored != null && !SharedSecretEncryptedFileHeader.IsOriginalSender(stored.FileMetadata.SenderOdinId, caller)))
            {
                throw new OdinSecurityException("Only a comment's author writes it");
            }

            // A tombstone keeps the group, not the referenced file
            if (metadata.FileState == FileState.Active && metadata.ReferencedFile?.GlobalTransitId != metadata.AppData?.GroupId)
            {
                throw new OdinClientException("A comment's group names the file it comments on", OdinClientErrorCode.InvalidReferenceFile);
            }

            // A comment is on a file its writer may read, as a peer's comment on any drive (IncomingFileAcl); every
            // live share holds Read, so the drive's is what is left to ask
            odinContext.PermissionsContext.AssertCanReadDrive(drive.Id);
            await driveAclAuthorizationService.AssertCallerMayAsync(drive, header, DrivePermission.Comment, odinContext);

        }

        /// <summary>
        /// Protects against using the wrong filesystem with a fileId
        /// </summary>
        /// <param name="serverMetadata"></param>
        /// <exception cref="OdinClientException"></exception>
        private void AssertValidFileSystemType(ServerMetadata serverMetadata)
        {
            if (serverMetadata.FileSystemType != GetFileSystemType())
            {
                //just in case the caller used the wrong drive service instance
                throw new OdinClientException(
                    $"Invalid SystemFileCategory.  This service only handles the FileSystemType of {GetFileSystemType()}");
            }
        }

        private Task<bool> ShouldRaiseDriveEventAsync(InternalDriveFileId file)
        {
            return Task.FromResult(!SystemDriveConstants.IsTransientTempDrive(file.DriveId));
        }

        /// <summary>
        /// Raises <see cref="DriveFileChangedNotification"/> for <paramref name="file"/>, if events are raised for its drive
        /// </summary>
        private async Task PublishFileChangedAsync(InternalDriveFileId file, ServerFileHeader header, IOdinContext odinContext,
            bool ignoreFeedDistribution = false, bool ignoreReactionPreviewCalculation = false, bool ignoreWebSocketNotification = false)
        {
            if (await TryShouldRaiseDriveEventAsync(file))
            {
                await TryPublishAsync(new DriveFileChangedNotification
                {
                    File = file,
                    ServerFileHeader = header,
                    OdinContext = odinContext,
                    IgnoreFeedDistribution = ignoreFeedDistribution,
                    IgnoreReactionPreviewCalculation = ignoreReactionPreviewCalculation,
                    IgnoreWebSocketNotification = ignoreWebSocketNotification
                });
            }
        }

        private async Task<bool> TryShouldRaiseDriveEventAsync(InternalDriveFileId file)
        {
            try
            {
                return await ShouldRaiseDriveEventAsync(file);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Publish Error occured");
                return false;
            }
        }

        /// <summary>
        /// For a reader that found no payload or thumbnail: a deleted file's tombstone keeps none (<see cref="TombstoneOf"/>),
        /// which it is told (<see cref="OdinFileDeletedException"/>, a 404 with its own code) rather than that the file isn't
        /// there.
        /// </summary>
        private static void AssertNotDeletedForPayloads(ServerFileHeader header)
        {
            if (header?.FileMetadata.FileState == FileState.Deleted)
            {
                throw new OdinFileDeletedException($"File {header.FileMetadata.File.FileId} is deleted; its payloads went with it");
            }
        }

        /// <summary>
        /// The tombstone a soft delete stores: the file's ids, group, types, dates and ACL, no content or payloads, and no
        /// unique id unless <paramref name="options"/> keeps it.  Not what a Private Share member gets for a file no
        /// longer shared with them, which holds less
        /// (<see cref="NoLongerSharedTombstoneOf"/>).  It keeps the key header, which opens nothing here (a copy of a payload
        /// on another drive keeps its key), for who may see it: on a
        /// zero-knowledge drive a client-locked one keeps it from callers without the drive's key (ZkDriveFiles.VisibleTo), and
        /// a Server Share drive's are relabelled with the rest when it is converted to one (ZkDriveConversionService).
        /// </summary>
        private static ServerFileHeader TombstoneOf(ServerFileHeader existingHeader, TombstoneOptions options)
        {
            var metadata = existingHeader.FileMetadata;
            var appData = existingHeader.FileMetadata.AppData;
            return new ServerFileHeader()
            {
                EncryptedKeyHeader = existingHeader.EncryptedKeyHeader,
                FileMetadata = new FileMetadata(existingHeader.FileMetadata.File)
                {
                    FileState = FileState.Deleted,
                    Created = metadata.Created,
                    Updated = UnixTimeUtc.Now().milliseconds,
                    TransitCreated = metadata.TransitCreated,
                    TransitUpdated = metadata.TransitUpdated,
                    SenderOdinId = metadata.SenderOdinId,
                    OriginalAuthor = metadata.OriginalAuthor,
                    GlobalTransitId = metadata.GlobalTransitId,
                    VersionTag = metadata.VersionTag,

                    AppData = new AppFileMetaData
                    {
                        // A tombstone deleted again keeps an id it kept: it stays taken until a hard delete
                        UniqueId = options?.KeepUniqueId == true || metadata.FileState == FileState.Deleted ? appData.UniqueId : null,
                        Tags = appData.Tags,
                        FileType = appData.FileType,
                        DataType = appData.DataType,
                        GroupId = appData.GroupId,
                        UserDate = appData.UserDate,
                        ArchivalStatus = appData.ArchivalStatus,

                        Content = "",
                        PreviewThumbnail = null,
                    },

                    ReferencedFile = null,
                    ReactionPreview = null,
                    IsEncrypted = false,
                    LocalAppData = null,
                    Payloads = null,
                    DataSource = null,
                },
                ServerMetadata = existingHeader.ServerMetadata
            };
        }

        /// <summary>
        /// What a Private Share member's sync and socket get for <paramref name="header"/> when they may not read it: its
        /// tombstone (<see cref="NoLongerSharedTombstoneOf"/>) while a row still names them, so their sync removes it; null,
        /// as for a missing file, when none does.  One answer for the query and the socket.
        /// </summary>
        public static ServerFileHeader NoLongerSharedViewOf(ServerFileHeader header, CallerShares sharedWithCaller) =>
            sharedWithCaller.Names(header.FileMetadata.File.FileId) ? NoLongerSharedTombstoneOf(header) : null;

        /// <summary>
        /// What a Private Share member's sync and socket get for a file a row names them on that they may no longer read
        /// (withdrawn, expired, a level below its group): its tombstone, without a key (docs/selective-share-pr3-plan.md, section 8).
        /// </summary>
        /// <remarks>
        /// Its ids, types and dates only, enough for a sync to remove it: it goes to everyone a row still names, after every
        /// change of the file, so none of the file's tags, folder, sender or version.
        /// </remarks>
        private static ServerFileHeader NoLongerSharedTombstoneOf(ServerFileHeader header)
        {
            var metadata = header.FileMetadata;
            return new ServerFileHeader
            {
                EncryptedKeyHeader = EncryptedKeyHeader.Empty(),
                FileMetadata = new FileMetadata(metadata.File)
                {
                    FileState = FileState.Deleted,
                    Created = metadata.Created,
                    Updated = metadata.Updated,
                    GlobalTransitId = metadata.GlobalTransitId,
                    AppData = new AppFileMetaData
                    {
                        FileType = metadata.AppData.FileType,
                        DataType = metadata.AppData.DataType,
                        Content = ""
                    },
                    IsEncrypted = false
                },
                // Not sent to an outside caller; kept for what builds the client header
                ServerMetadata = new ServerMetadata
                {
                    AccessControlList = header.ServerMetadata.AccessControlList,
                    FileSystemType = header.ServerMetadata.FileSystemType
                }
            };
        }

        /// <returns>The tombstone written; null when the delete failed</returns>
        private async Task<ServerFileHeader> WriteDeletedFileHeader(ServerFileHeader existingHeader, IOdinContext odinContext,
            WriteSecondDatabaseRowBase markComplete, TombstoneOptions options)
        {
            var file = existingHeader.FileMetadata.File;
            var payloadsToDelete = existingHeader.FileMetadata.Payloads ?? [];

            var deletedServerFileHeader = TombstoneOf(existingHeader, options);

            var drive = await DriveManager.GetDriveAsync(file.DriveId);

            bool success = false;
            try
            {
                await using (var tx = await db.BeginStackedTransactionAsync())
                {
                    await WriteFileHeaderInternal(deletedServerFileHeader, odinContext);

                    // Clearing the summary moves modified again; the tombstone, its event and the caller carry that
                    // final time, as the feed does
                    var modified = await longTermStorageManager.DeleteReactionSummary(drive, file.FileId);
                    deletedServerFileHeader.FileMetadata.SetCreatedModifiedWithDatabaseValue(
                        deletedServerFileHeader.FileMetadata.Created, modified);
                    await longTermStorageManager.DeleteTransferHistoryAsync(drive, deletedServerFileHeader.FileMetadata.File.FileId);

                    _logger.LogDebug("{method} -> markComplete {message}",
                        nameof(WriteDeletedFileHeader),
                        markComplete == null ? "is not configured" : "will be called");

                    if (markComplete != null)
                    {
                        int n = await markComplete.ExecuteAsync();
                        if (n != 1)
                            throw new OdinSystemException("Hum, unable to mark the inbox record as completed, aborting");
                    }

                    tx.Commit();
                }

                success = true;

                if (await TryShouldRaiseDriveEventAsync(file))
                {
                    await TryPublishAsync(new DriveFileDeletedNotification
                    {
                        PreviousServerFileHeader = existingHeader,
                        IsHardDelete = false,
                        File = file,
                        ServerFileHeader = deletedServerFileHeader,
                        OdinContext = odinContext,
                    });
                }
            }
            catch (OdinSecurityException)
            {
                throw;
            }
            catch (OdinClientException)
            {
                throw;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error occured");
            }
            finally
            {
                if (success)
                {
                    await longTermStorageManager.TryHardDeletePayloadsOf(drive, existingHeader.FileMetadata, payloadsToDelete);
                }
            }

            return success ? deletedServerFileHeader : null;
        }

        private async Task<ServerFileHeader> CreateServerHeaderInternal(InternalDriveFileId targetFile, KeyHeader keyHeader,
            FileMetadata metadata,
            ServerMetadata serverMetadata, IOdinContext odinContext)
        {
            serverMetadata.FileSystemType = GetFileSystemType();

            return new ServerFileHeader()
            {
                EncryptedKeyHeader = metadata.IsEncrypted
                    ? await this.EncryptKeyHeader(targetFile.DriveId, keyHeader, odinContext)
                    : EncryptedKeyHeader.Empty(),
                FileMetadata = metadata,
                ServerMetadata = serverMetadata
            };
        }

        /// <param name="confirmAMiss">For a write: a cached "no such file" is read again past the cache (#2323)</param>
        private async Task<ServerFileHeader> GetServerFileHeaderInternal(InternalDriveFileId file, IOdinContext odinContext,
            bool includeExpired = false, bool aclDeniedAsMissing = false, bool confirmAMiss = false) =>
            (await ReadForCallerAsync(file, odinContext, includeExpired, aclDeniedAsMissing, confirmAMiss)).header;

        /// <summary>
        /// The stored header the caller may read, and on a Private Share drive the caller's shares it was read through,
        /// from the one read the read rule made of them; with its drive, which building the caller's header asks again.
        /// </summary>
        private async Task<(ServerFileHeader header, CallerShares shares, StorageDrive drive)> ReadForCallerAsync(InternalDriveFileId file,
            IOdinContext odinContext, bool includeExpired = false, bool aclDeniedAsMissing = false, bool confirmAMiss = false)
        {
            var drive = await DriveManager.GetDriveAsync(file.DriveId);
            var header = await longTermStorageManager.GetServerFileHeader(drive, file.FileId, GetFileSystemType(), confirmAMiss);

            if (null == header)
            {
                return (null, null, drive);
            }

            // Belt and braces for the window between a TTL coming due and its job actually running.
            // Jobs lag; a file must never outlive its stated life just because the runner is busy.
            // The delete paths pass includeExpired so the expiry job can still see what it must remove.
            if (!includeExpired && IsExpired(header))
            {
                return (null, null, drive);
            }

            // Not where the file is removed (the delete paths and the TTL jobs, which pass includeExpired): a tombstone needs no
            // key header the server can open
            if (!includeExpired)
            {
                await ConvertDepositsAsync(drive, [header], odinContext);
            }

            if (await IsSendersOwnFileAsync(drive, header, odinContext))
            {
                return (header, null, drive);
            }

            // Marked for its sender, who may not change it unread (a shared file): drive Read too, which GetServerFileHeader
            // left to here
            if (odinContext.SendersOwnFile?.File == file)
            {
                await AssertCanReadDriveAsync(file.DriveId, odinContext);
            }

            var shares = await driveAclAuthorizationService.FilesSharedWithCallerAsync(drive, [header], odinContext);

            // Left out like a query does, when the caller asks for that
            if (!await driveAclAuthorizationService.CallerMayReadAsync(drive, header, odinContext, shares))
            {
                return aclDeniedAsMissing ? (null, null, drive) : throw new OdinSecurityException("No access permitted to the file");
            }

            return (header, shares, drive);
        }

        /// <summary>
        /// Whether the context changes <paramref name="header"/> for its original sender, who may change a file they sent
        /// without reading it (docs/file-access.md, "Changing a file you sent"): on a Private Share drive only while the
        /// file has no share, since once it has one the shares decide.  A context marked for the file by anyone else than
        /// its sender is refused.
        /// </summary>
        private async Task<bool> IsSendersOwnFileAsync(StorageDrive drive, ServerFileHeader header, IOdinContext odinContext)
        {
            if (odinContext.SendersOwnFile is not { } own || own.File != header.FileMetadata.File)
            {
                return false;
            }

            if (!SharedSecretEncryptedFileHeader.IsOriginalSender(header.FileMetadata.SenderOdinId, own.Sender))
            {
                throw new OdinSecurityException($"{own.Sender} didn't send file {own.File.FileId}");
            }

            return await SenderMayChangeAsync(drive, header);
        }

        /// <summary>
        /// Whether a file's sender changes it without reading it: always, but on a Private Share drive only a standard file
        /// with no share, since once it has one the shares decide, and a comment there goes by the shares of the file it
        /// comments on.
        /// </summary>
        public async Task<bool> SenderMayChangeAsync(StorageDrive drive, ServerFileHeader header) =>
            !drive.IsSelectiveShare ||
            (GetFileSystemType() == FileSystemType.Standard &&
             !await db.DriveAclIndex.HasRowsAsync(drive.Id, header.FileMetadata.File.FileId));

        /// <summary>
        /// A change of <paramref name="stored"/> arriving from a peer on a Private Share drive: its original sender's while
        /// it has no share, otherwise a member's through a live share with <c>Write</c> on it (docs/file-access.md, "Changing
        /// a file you sent").  Asked before anything is staged; the header write asks again.
        /// </summary>
        public Task AssertMayChangeSharedFileAsync(StorageDrive drive, ServerFileHeader stored, IOdinContext odinContext) =>
            AssertSenderOrShareMayWriteAsync(drive, stored, odinContext.GetCallerOdinIdOrFail(), odinContext);

        /// <summary>
        /// A file whose payloads are remote has none stored here: bytes copied in would be listed as remote, never served,
        /// and never deleted with the file
        /// </summary>
        private static void AssertPayloadsAreStoredHere(ServerFileHeader existing)
        {
            if (existing.FileMetadata.PayloadsAreRemote)
            {
                throw new OdinClientException("Cannot add a payload to a file whose payloads are remote",
                    OdinClientErrorCode.CannotModifyRemotePayloadIdentity);
            }
        }

        /// <summary>A file sent again keeps its data source.</summary>
        internal static void AssertSameDataSource(ServerFileHeader existing, FileMetadata newMetadata)
        {
            if (!DataSource.AreSame(existing.FileMetadata.DataSource, newMetadata.DataSource))
            {
                throw new OdinClientException("Cannot change RemotePayloadIdentity on file updates",
                    OdinClientErrorCode.CannotModifyRemotePayloadIdentity);
            }
        }

        /// <summary>
        /// The version tag for a save that changes none of the file's content (its expiry starting or hastened, its
        /// archival status): a peer's last write the file still had carries over to it, so the save doesn't end its sender's
        /// right to change the file (docs/file-access.md, "Changing a file you sent").
        /// </summary>
        private static Guid CarrySendersWrite(ServerFileHeader header)
        {
            var versionTag = DriveFileUtility.CreateVersionTag();
            if (header.ServerMetadata.SendersWrite is { } last && last.IsCurrentFor(header.FileMetadata))
            {
                header.ServerMetadata.SendersWrite = last.WithVersionTag(versionTag);
            }

            return versionTag;
        }

        /// <summary>An update keeps a file encrypted or unencrypted: its payloads were written that way.</summary>
        internal static void AssertSameEncryption(ServerFileHeader existing, FileMetadata newMetadata)
        {
            if (existing.FileMetadata.IsEncrypted != newMetadata.IsEncrypted)
            {
                throw new OdinClientException("Cannot change encryption when updating a file since your payloads might be invalidated",
                    OdinClientErrorCode.ArgumentError);
            }
        }

        /// <summary>
        /// True when this file's <see cref="FileMetadata.Ttl"/> has come due. A pending
        /// (expire-after-first-read) TTL counts as expired once its unread backstop has passed.
        /// </summary>
        public static bool IsExpired(ServerFileHeader header)
        {
            var metadata = header.FileMetadata;
            var dueAt = FileTtl.ExpiresAt(metadata.Ttl, metadata.Created);
            return dueAt != null && dueAt.Value <= UnixTimeUtc.Now().milliseconds;
        }

        /// <summary>
        /// Queues the delete for a newly committed file that carries a TTL. Never allowed to fail the
        /// write: a file that got stored but whose job did not queue is recoverable, a write that
        /// rolled back because the scheduler hiccuped is not.
        /// </summary>
        private async Task TryScheduleExpiryAsync(ServerFileHeader header, IOdinContext odinContext)
        {
            if (header == null || FileTtl.IsNever(header.FileMetadata.Ttl))
            {
                return;
            }

            try
            {
                await fileExpiryScheduler.ScheduleExpiryAsync(header, odinContext);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Failed to schedule expiry for file {file} on drive {drive}",
                    header.FileMetadata.File.FileId, header.FileMetadata.File.DriveId);
            }
        }

        /// <summary>
        /// Turns a pending (negative) TTL into a real point in time on this copy's first payload read,
        /// then queues the delete. This is the whole mechanism behind expire-after-reading, and it is
        /// deliberately hung off the payload read rather than the header read: mail clients and
        /// security scanners prefetch links, and the payload URL is not in the message.
        ///
        /// The write advances the version tag, because it must: <c>TableDriveMainIndex.cs:71</c>
        /// refuses an upsert that reuses the existing tag outright. That is arguably the honest
        /// outcome anyway - the file really did change state, and a client watching a burn countdown
        /// wants to see it. The cost is that a client holding the pre-read version tag will lose an
        /// optimistic-concurrency update it attempts afterwards.
        ///
        /// The re-read inside the transaction means a second concurrent reader finds the TTL already
        /// resolved and leaves it alone. Two readers racing at exactly the same instant could still
        /// both write; the values would differ by at most a few milliseconds, which is harmless.
        /// </summary>
        private async Task TryResolveTtlOnFirstReadAsync(ServerFileHeader header, IOdinContext odinContext)
        {
            if (!FileTtl.IsPendingFirstRead(header.FileMetadata.Ttl))
            {
                return;
            }

            var file = header.FileMetadata.File;

            try
            {
                var drive = await DriveManager.GetDriveAsync(file.DriveId);
                var resolved = FileTtl.ResolveFirstRead(header.FileMetadata.Ttl, UnixTimeUtc.Now());

                await using (var tx = await db.BeginStackedTransactionAsync())
                {
                    var fresh = await longTermStorageManager.GetServerFileHeader(drive, file.FileId, GetFileSystemType());
                    if (fresh == null || !FileTtl.IsPendingFirstRead(fresh.FileMetadata.Ttl))
                    {
                        return; // already read, already resolved by someone else
                    }

                    fresh.FileMetadata.Ttl = resolved;
                    await longTermStorageManager.SaveFileHeader(drive, fresh, useThisVersionTag: CarrySendersWrite(fresh));
                    tx.Commit();
                }

                header.FileMetadata.Ttl = resolved;

                await fileExpiryScheduler.ScheduleExpiryAtAsync(
                    file, header.ServerMetadata.FileSystemType, resolved, odinContext.Tenant);

                _logger.LogDebug("Resolved expire-after-read TTL for file {file} on drive {drive} to {resolved}",
                    file.FileId, file.DriveId, resolved);
            }
            catch (Exception e)
            {
                // A read must not fail because the clock could not be started.
                _logger.LogError(e, "Failed to resolve TTL on first read for file {file} on drive {drive}",
                    file.FileId, file.DriveId);
            }
        }

        /// <summary>
        /// Applies the shorten-only rule: an update may bring a file's death forward but never push it
        /// out. See <see cref="FileTtl.Shortest"/> for why this clamps instead of throwing.
        /// </summary>
        private void ApplyShortenOnlyTtl(FileMetadata existing, FileMetadata incoming)
        {
            var clamped = FileTtl.Shortest(incoming.Ttl, existing.Ttl, existing.Created);
            if (clamped != incoming.Ttl)
            {
                _logger.LogInformation(
                    "Update to file {file} tried to extend Ttl from {existingTtl} to {incomingTtl}; keeping the existing",
                    existing.File.FileId, existing.Ttl, incoming.Ttl);
            }

            incoming.Ttl = clamped;
        }

        /// <summary>
        /// Brings a file's death forward to now, at the request of a caller who can READ it. Safe to
        /// expose anonymously for exactly one reason: anyone who can make this call already holds the
        /// content, so the only thing they can take away is remaining lifetime - and only from a file
        /// that is already dying. A file with no Ttl is refused outright: hastening is not killing,
        /// and an anonymous visitor must never be able to destroy permanent public data.
        /// For anyone but the owner, the owner's apps and the server (who keep what they had), only on a drive that blocks
        /// enumeration
        /// (<see cref="StorageDrive.BlockEnumeration"/>): there a caller reaches a file only by the address they were given,
        /// so "they can read it" means "they hold its link". On a drive anyone can list, whoever lists it could expire every
        /// file on it.
        /// </summary>
        public async Task<bool> HastenExpiryAsync(InternalDriveFileId file, IOdinContext odinContext)
        {
            await AssertCanReadDriveAsync(file.DriveId, odinContext);

            // Refused for whoever could list the drive to find what to expire; the owner, the owner's apps and the server keep
            // what they had before the option existed
            var drive = await DriveManager.GetDriveAsync(file.DriveId, failIfInvalid: true);
            if (!drive.BlockEnumeration && !DriveAclAuthorizationService.PassesEveryAcl(odinContext.Caller))
            {
                throw new OdinClientException("Only a file on a drive that can't be listed can be expired early",
                    OdinClientErrorCode.ArgumentError);
            }

            // Not confirmed (#2323): best effort, and open to anonymous callers, whose random ids a cached miss answers
            var header = await GetServerFileHeaderInternal(file, odinContext);
            if (header == null)
            {
                return false; // gone already, or never was - the caller cannot tell, on purpose
            }

            if (FileTtl.IsNever(header.FileMetadata.Ttl))
            {
                throw new OdinClientException("Only a file that already expires can be expired early",
                    OdinClientErrorCode.ArgumentError);
            }

            var nowMs = UnixTimeUtc.Now().milliseconds;

            await using (var tx = await db.BeginStackedTransactionAsync())
            {
                var fresh = await longTermStorageManager.GetServerFileHeader(drive, file.FileId, GetFileSystemType());
                if (fresh == null)
                {
                    return false;
                }

                // Shorten-only by construction: now is earlier than any live absolute Ttl, and a
                // pending negative Ttl resolves to at-least-now. Never extend, never resurrect.
                fresh.FileMetadata.Ttl = nowMs;
                await longTermStorageManager.SaveFileHeader(drive, fresh, useThisVersionTag: CarrySendersWrite(fresh));
                tx.Commit();
            }

            try
            {
                await fileExpiryScheduler.ScheduleExpiryAtAsync(
                    file, header.ServerMetadata.FileSystemType, nowMs, odinContext.Tenant);
            }
            catch (Exception e)
            {
                // The file is already dead - Ttl <= now refuses every read - the job only tombstones
                // it eagerly. Same best-effort stance as TryScheduleExpiryAsync.
                _logger.LogError(e, "Failed to schedule eager tombstoning of hastened file {file} on drive {drive}",
                    file.FileId, file.DriveId);
            }

            _logger.LogInformation("Expiry hastened to now for file {file} on drive {drive}",
                file.FileId, file.DriveId);

            return true;
        }

        /// <summary>
        /// Loads a header for the TTL jobs, which must be able to see a file precisely because it has
        /// expired. Every other read path hides expired files.
        /// </summary>
        public async Task<ServerFileHeader> GetServerFileHeaderForExpiry(InternalDriveFileId file, IOdinContext odinContext)
        {
            return await GetServerFileHeaderInternal(file, odinContext, includeExpired: true, confirmAMiss: true);
        }

        /// <summary>
        /// Moves <see cref="FileMetadata.TransitUpdated"/> to now on a peer's change, and otherwise keeps the stored one,
        /// whatever the new metadata holds
        /// </summary>
        private static void SetTransitUpdated(FileMetadata stored, FileMetadata newMetadata, bool changedByPeer)
        {
            newMetadata.TransitUpdated = changedByPeer ? UnixTimeUtc.Now() : stored.TransitUpdated;
        }

        private async Task OverwriteMetadataInternal(KeyHeader newKeyHeader, ServerFileHeader existingServerHeader, FileMetadata newMetadata,
            ServerMetadata newServerMetadata,
            IOdinContext odinContext, Guid? useThisVersionTag = null, bool changedByPeer = false)
        {
            if (newMetadata.IsEncrypted && !ByteArrayUtil.IsStrongKey(newKeyHeader?.Iv))
            {
                throw new OdinClientException("KeyHeader Iv is not specified or is too weak");
            }

            AssertActiveForUpdate(existingServerHeader);

            AssertSameEncryption(existingServerHeader, newMetadata);

            var targetFile = existingServerHeader.FileMetadata.File;
            newMetadata.File = targetFile;
            newMetadata.SetCreatedModifiedWithDatabaseValue(existingServerHeader.FileMetadata.Created,
                existingServerHeader.FileMetadata.Updated);
            newMetadata.GlobalTransitId = existingServerHeader.FileMetadata.GlobalTransitId;
            newMetadata.FileState = existingServerHeader.FileMetadata.FileState;
            newMetadata.Payloads = existingServerHeader.FileMetadata.Payloads;
            newMetadata.ReactionPreview = existingServerHeader.FileMetadata.ReactionPreview;
            // Not written here (a column of its own), but the event this write raises shows the file's own (#2187)
            newMetadata.LocalAppData = existingServerHeader.FileMetadata.LocalAppData;
            newMetadata.OriginalAuthor = existingServerHeader.FileMetadata.OriginalAuthor;
            newMetadata.SenderOdinId = existingServerHeader.FileMetadata.SenderOdinId;
            // A copy received over transit keeps the time it arrived through its owner's own update (#2101).  Only a peer's
            // update sets one (PeerFileUpdateWriter), and keeps it
            if (newMetadata.TransitCreated.milliseconds == 0)
            {
                newMetadata.TransitCreated = existingServerHeader.FileMetadata.TransitCreated;
            }

            SetTransitUpdated(existingServerHeader.FileMetadata, newMetadata, changedByPeer);

            ApplyShortenOnlyTtl(existingServerHeader.FileMetadata, newMetadata);

            //fields we keep
            newServerMetadata.FileSystemType = existingServerHeader.ServerMetadata.FileSystemType;
            newServerMetadata.OriginalRecipientCount = existingServerHeader.ServerMetadata.OriginalRecipientCount;

            //only change the IV if the file was encrypted
            if (existingServerHeader.FileMetadata.IsEncrypted)
            {
                ZkDriveFiles.AssertFitsUpdate(existingServerHeader, newKeyHeader, odinContext);

                // A client-locked key header is stored as the client sent it (past the drive's check); any other takes
                // the file's AES key with the new IV.  Critical Note: if the key header's AES key does not match the
                // payload's encryption, the data is lost forever (for-ev-er, capish?); the server can't check it for a
                // client-locked one
                var keyHeader = newKeyHeader is ClientLockedKeyHeader
                    ? newKeyHeader
                    : new KeyHeader
                    {
                        Iv = newKeyHeader.Iv,
                        AesKey = DriveFileUtility.OpenWithStorageKey(existingServerHeader, odinContext).AesKey
                    };

                existingServerHeader.EncryptedKeyHeader = await this.EncryptKeyHeader(targetFile.DriveId, keyHeader, odinContext);
            }

            existingServerHeader.FileMetadata = newMetadata;
            existingServerHeader.ServerMetadata = newServerMetadata;
            await WriteFileHeaderInternal(existingServerHeader, odinContext, useThisVersionTag); // Sets header.FileMetadata.Created/Updated
            await TryScheduleExpiryAsync(existingServerHeader, odinContext);
        }

        /// <summary>
        /// Copies payloads and thumbs to long term storage
        /// </summary>
        /// <returns>List of all files copied (directory and filename)</returns>
        /// <param name="committedPayloads">
        /// Payloads the currently committed header references. On failure they must survive the rollback: an
        /// incoming descriptor that shares Key and Uid with one of them resolves to the same stored object, so
        /// "undo the copy" would delete live bytes rather than the copy. Null/empty for a brand-new file, where
        /// nothing is committed yet and every incoming payload is genuinely an orphan.
        /// </param>
        /// <param name="payloadsToCopy">Those copied from another stored file, not from <paramref name="sourceArea"/>, by payload key</param>
        private async Task CopyPayloadsAndThumbnailsToLongTermStorage(InternalDriveFileId originFile, InternalDriveFileId targetFile,
            List<PayloadDescriptor> descriptors, StorageDrive drive, StagingArea sourceArea,
            List<PayloadDescriptor> committedPayloads = null,
            IReadOnlyDictionary<string, PayloadToCopy> payloadsToCopy = null)
        {
            // [UploadTiming] Diagnostic: time the whole commit-to-long-term loop (payloads uploaded sequentially here).
            var totalSw = System.Diagnostics.Stopwatch.StartNew();
            var payloadCount = descriptors?.Count ?? 0;
            var thumbnailCount = descriptors?.Sum(d => d.Thumbnails?.Count() ?? 0) ?? 0;
            _logger.LogInformation(
                "[UploadTiming] Commit-to-long-term START fileId:{fileId} payloads:{payloads} thumbnails:{thumbnails}",
                targetFile.FileId, payloadCount, thumbnailCount);
            try
            {
                foreach (var descriptor in descriptors)
                {
                    await CopyPayloadAndThumbnailsToLongTermStorage(originFile, targetFile, drive, descriptor, sourceArea,
                        payloadsToCopy?.GetValueOrDefault(descriptor.Key));
                }

                _logger.LogInformation(
                    "[UploadTiming] Commit-to-long-term DONE fileId:{fileId} payloads:{payloads} thumbnails:{thumbnails} totalMs:{totalMs}",
                    targetFile.FileId, payloadCount, thumbnailCount, totalSw.ElapsedMilliseconds);
            }
            catch
            {
                _logger.LogWarning(
                    "[UploadTiming] Commit-to-long-term FAILED fileId:{fileId} totalMs:{totalMs}",
                    targetFile.FileId, totalSw.ElapsedMilliseconds);
                await longTermStorageManager.TryHardDeleteCopiedPayloads(drive, targetFile.FileId,
                    PayloadStorage.ExcludeStillLive(descriptors, committedPayloads));
                throw;
            }
        }

        /// <summary>
        /// Copies payload and thumbs to long term storage
        /// </summary>
        private async Task CopyPayloadAndThumbnailsToLongTermStorage(InternalDriveFileId originFile, InternalDriveFileId targetFile,
            StorageDrive drive, PayloadDescriptor descriptor, StagingArea sourceArea, PayloadToCopy payloadToCopy)
        {
            if (payloadToCopy != null)
            {
                await longTermStorageManager.CopyPayloadWithinLongTermAsync(payloadToCopy, targetFile, descriptor);
                return;
            }

            if (sourceArea == StagingArea.LongTerm)
            {
                // The peer receive path already streamed this payload straight to long-term under
                // originFile.FileId (no inbox folder). For a brand-new file the incoming fileId IS the final fileId,
                // so the bytes are already at their destination and there is nothing to copy. For an
                // overwrite/update the target fileId differs, so relocate within long-term.
                if (originFile.FileId != targetFile.FileId)
                {
                    await longTermStorageManager.MovePayloadWithinLongTermAsync(drive, originFile.FileId, targetFile.FileId,
                        descriptor);
                }

                return;
            }

            var sourceStore = ResolveStore(sourceArea);

            var payloadExtension = TenantPathManager.GetBasePayloadFileNameAndExtension(descriptor.Key, descriptor.Uid);
            var sourceFilePath = Path.Combine(StagingRoot(sourceArea, drive), TenantPathManager.GetFilename(originFile.FileId, payloadExtension));

            // [UploadTiming] Diagnostic: time this single payload's copy to long-term storage.
            var payloadSw = System.Diagnostics.Stopwatch.StartNew();
            await longTermStorageManager.CopyPayloadToLongTermAsync(
                drive,
                targetFile.FileId,
                descriptor,
                sourceFilePath,
                sourceStore);
            _logger.LogInformation(
                "[UploadTiming] Payload copied to long-term fileId:{fileId} payloadKey:{key} elapsedMs:{elapsedMs}",
                targetFile.FileId, descriptor.Key, payloadSw.ElapsedMilliseconds);

            foreach (var thumb in descriptor.Thumbnails ?? [])
            {
                var thumbExt = TenantPathManager.GetThumbnailFileNameAndExtension(
                    descriptor.Key, descriptor.Uid, thumb.PixelWidth, thumb.PixelHeight);

                var sourceThumbnail = Path.Combine(StagingRoot(sourceArea, drive), TenantPathManager.GetFilename(originFile.FileId, thumbExt));
                // [UploadTiming] Diagnostic: time this single thumbnail's copy to long-term storage.
                var thumbSw = System.Diagnostics.Stopwatch.StartNew();
                await longTermStorageManager.CopyThumbnailToLongTermAsync(drive, targetFile.FileId, sourceThumbnail, descriptor,
                    thumb, sourceStore);
                _logger.LogInformation(
                    "[UploadTiming] Thumbnail copied to long-term fileId:{fileId} payloadKey:{key} {w}x{h} elapsedMs:{elapsedMs}",
                    targetFile.FileId, descriptor.Key, thumb.PixelWidth, thumb.PixelHeight, thumbSw.ElapsedMilliseconds);
            }
        }

        private async Task<List<string>> GetMissingPayloadsAsync(FileMetadata metadata)
        {
            var missingPayloads = new List<string>();
            var drive = await DriveManager.GetDriveAsync(metadata.File.DriveId);

            // special exception *eye roll*.  really need to root this feed thing out of the core
            if (drive.TargetDriveInfo == FeedApp.FeedDrive)
            {
                return missingPayloads;
            }

            var fileId = metadata.File.FileId;
            foreach (var payloadDescriptor in metadata.Payloads ?? [])
            {
                bool payloadExists = await longTermStorageManager.PayloadExistsOnDiskAsync(drive, fileId, payloadDescriptor);
                if (!payloadExists)
                {
                    missingPayloads.Add(TenantPathManager.GetPayloadFileName(fileId, payloadDescriptor.Key, payloadDescriptor.Uid));
                }

                foreach (var thumbnailDescriptor in payloadDescriptor.Thumbnails ?? [])
                {
                    var thumbExists = await longTermStorageManager.ThumbnailExistsOnDiskAsync(drive, fileId, payloadDescriptor,
                        thumbnailDescriptor);
                    if (!thumbExists)
                    {
                        missingPayloads.Add(TenantPathManager.GetThumbnailFileName(fileId, payloadDescriptor.Key, payloadDescriptor.Uid,
                            thumbnailDescriptor.PixelWidth,
                            thumbnailDescriptor.PixelHeight));
                    }
                }
            }

            return missingPayloads;
        }

        public async Task AssertPayloadsExistOnFileSystemAsync(ServerFileHeader header)
        {
            var metadata = header.FileMetadata;
            if (metadata.PayloadsAreRemote)
            {
                return;
            }

            var sl = await GetMissingPayloadsAsync(metadata);

            if (sl.Count > 0)
            {
                _logger.LogError("File metadata ({file}) missing these payloads / thumbnails:[{pt}]",
                    metadata.File,
                    string.Join(",", sl));

                // throw new OdinFileHeaderHasCorruptPayloadException(
                //     $"File metadata ({metadata.File.ToString()}) missing these payloads / thumbnails:" +
                //     string.Join(",", sl));
            }
        }

        private async Task AssertDriveIsNotArchived(Guid driveId, IOdinContext odinContext) =>
            (await DriveManager.GetDriveAsync(driveId))?.AssertNotArchivedFor(odinContext);
    }
}