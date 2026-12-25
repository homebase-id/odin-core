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
using Odin.Core.Storage.Database.Identity.Connection;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Tasks;
using Odin.Core.Time;
using Odin.Services.Base;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Util;

namespace Odin.Services.Drives.DriveCore.Storage
{
    public class LongTermStorageManager(
        ILogger<LongTermStorageManager> logger,
        LongTermPayloadStore longTermPayloadStore,
        DriveQuery driveQuery,
        ScopedIdentityTransactionFactory scopedIdentityTransactionFactory,
        TableDriveTransferHistory tableDriveTransferHistory,
        TableDriveMainIndexCached driveMainIndex,
        TenantContext tenantContext,
        IForgottenTasks forgottenTasks)
    {
        private readonly TenantPathManager _tenantPathManager = tenantContext.TenantPathManager;

        /// <summary>
        /// Creates an Id for storing a file
        /// </summary>
        /// <returns></returns>
        public Guid CreateFileId()
        {
            return SequentialGuid.CreateGuid();
        }

        /// <inheritdoc cref="DriveQuery.GetStoredFileHeaderAsync"/>
        public Task<ServerFileHeader> GetStoredFileHeaderAsync(Guid driveId, Guid fileId, FileSystemType fileSystemType) =>
            driveQuery.GetStoredFileHeaderAsync(driveId, fileId, fileSystemType);

        /// <summary>
        /// Writes a file header to the database: a new file's (<paramref name="newFile"/>), or a change of a stored one,
        /// written only over the row as read
        /// </summary>
        public async Task SaveFileHeader(StorageDrive drive, ServerFileHeader header, Guid? useThisVersionTag, bool newFile = false)
        {
            OdinValidationUtils.AssertNotNull(header, nameof(header));
            await driveQuery.SaveFileHeaderAsync(drive, header, useThisVersionTag, newFile);
        }

        /// <summary>
        /// Sets only the key header of each file still at the version tag it was read at, leaving the version tag and
        /// modified as they are, in one transaction; returns the files that had moved on.
        /// </summary>
        public async Task<List<Guid>> SaveKeyHeadersKeepingVersionTagAsync(Guid driveId,
            IReadOnlyCollection<(Guid FileId, Guid VersionTag, string EncryptedKeyHeader)> headers)
        {
            await using var tx = await scopedIdentityTransactionFactory.BeginStackedTransactionAsync();
            var moved = await driveMainIndex.UpdateEncryptedKeyHeadersAsync(driveId, headers);
            tx.Commit();
            return moved;
        }

        public async Task SaveLocalMetadataAsync(InternalDriveFileId file, LocalAppMetadata metadata, Guid newVersionTag)
        {
            OdinValidationUtils.AssertIsTrue(file.IsValid(), "file is invalid");

            var json = OdinSystemSerializer.Serialize(metadata);
            await driveQuery.SaveLocalMetadataAsync(file.DriveId, file.FileId, metadata.VersionTag, json, newVersionTag);
        }

        public async Task SaveLocalMetadataTagsAsync(InternalDriveFileId file, LocalAppMetadata metadata, Guid newVersionTag)
        {
            OdinValidationUtils.AssertIsTrue(file.IsValid(), "file is invalid");
            await driveQuery.SaveLocalMetadataTagsAsync(file.DriveId, file.FileId, metadata, newVersionTag);
        }

        public async Task SoftDeleteFileHeader(ServerFileHeader header)
        {
            OdinValidationUtils.AssertNotNull(header, nameof(header));
            await driveQuery.SoftDeleteFileHeader(header);
        }

        public async Task<(RecipientTransferHistory updatedHistory, UnixTimeUtc modifiedTime)> InitiateTransferHistoryAsync(
            Guid driveId,
            Guid fileId,
            OdinId recipient)
        {
            logger.LogDebug("InitiateTransferHistoryAsync for file: {f} on drive: {d}", fileId, driveId);

            await using var tx = await scopedIdentityTransactionFactory.BeginStackedTransactionAsync();
            var added = await tableDriveTransferHistory.TryAddInitialRecordAsync(driveId, fileId, recipient);
            if (!added)
            {
                logger.LogDebug("InitiateTransferHistoryAsync: Insert failed, now updating for file: {f} on drive: {d}", fileId, driveId);

                var affectedRows = await tableDriveTransferHistory.UpdateTransferHistoryRecordAsync(driveId, fileId, recipient,
                    latestTransferStatus: null,
                    latestSuccessfullyDeliveredVersionTag: null,
                    isInOutbox: true,
                    readByRecipientTimestamp: null);

                if (affectedRows != 1)
                {
                    throw new OdinSystemException($"Failed to initiate transfer history for recipient:{recipient}.  " +
                                                  $"Could not add or update transfer record");
                }
            }

            var (history, modified) = await UpdateTransferHistorySummary(driveId, fileId);

            tx.Commit();

            return (history, modified);
        }

        public async Task<(RecipientTransferHistory updatedHistory, UnixTimeUtc modifiedTime)> SaveTransferHistoryAsync(Guid driveId,
            Guid fileId, OdinId recipient,
            UpdateTransferHistoryData updateData)
        {
            OdinValidationUtils.AssertNotNull(updateData, nameof(updateData));

            logger.LogDebug("Begin Transaction for SaveTransferHistoryAsync file: {f}, driveId {d}. UpdateData: {u}", fileId, driveId,
                updateData.ToDebug());

            await using var tx = await scopedIdentityTransactionFactory.BeginStackedTransactionAsync();

            await tableDriveTransferHistory.UpdateTransferHistoryRecordAsync(driveId, fileId, recipient,
                (int?)updateData.LatestTransferStatus,
                updateData.VersionTag,
                updateData.IsInOutbox,
                updateData.ReadByRecipientTimestamp);

            var (history, modified) = await UpdateTransferHistorySummary(driveId, fileId);

            tx.Commit();

            logger.LogDebug("End Transaction for SaveTransferHistoryAsync file: {f}, driveId {d}", fileId, driveId);

            return (history, modified);
        }

        private async Task<(RecipientTransferHistory history, UnixTimeUtc modified)> UpdateTransferHistorySummary(Guid driveId,
            Guid fileId)
        {
            var fileTransferHistory = await GetTransferHistory(driveId, fileId);

            var history = new RecipientTransferHistory()
            {
                Summary = new TransferHistorySummary()
                {
                    TotalInOutbox = fileTransferHistory.Count(h => h.IsInOutbox),
                    // A recipient the outbox is still retrying (server down, out of storage, ...) is pending, not
                    // failed. It counts as failed only once it has left the outbox: given up on, it becomes
                    // SendingServerTooManyAttempts (or another unrecoverable status) with IsInOutbox = false
                    TotalFailed = fileTransferHistory.Count(h => !h.IsInOutbox && !ReachedRecipient(h.LatestTransferStatus) &&
                                                                 h.LatestTransferStatus != LatestTransferStatus.None),
                    TotalDelivered = fileTransferHistory.Count(h => ReachedRecipient(h.LatestTransferStatus)),
                    TotalReadByRecipient = fileTransferHistory.Count(h => h.IsReadByRecipient)
                }
            };

            var json = OdinSystemSerializer.Serialize(history);

            var (_, modified) = await driveMainIndex.UpdateTransferSummaryAsync(driveId, fileId, json);

            // TODO: What if count is zero?

            return (history, new UnixTimeUtc(modified));
        }

        /// <summary>
        /// Whether a recipient counts as delivered in a file's totals: also one who has since deleted their copy, whose own
        /// status says so (<see cref="LatestTransferStatus.RecipientIdentityReturnedFileDeleted"/>).  The file reached them,
        /// and the totals, which an app shows a message's state from, don't tell their delete apart.
        /// </summary>
        private static bool ReachedRecipient(LatestTransferStatus status) =>
            status is LatestTransferStatus.Delivered or LatestTransferStatus.RecipientIdentityReturnedFileDeleted;

        public async Task DeleteTransferHistoryAsync(StorageDrive drive, Guid fileId)
        {
            await tableDriveTransferHistory.DeleteAllRowsAsync(drive.Id, fileId);
        }

        public async Task SaveReactionHistory(StorageDrive drive, Guid fileId, ReactionSummary summary)
        {
            OdinValidationUtils.AssertNotNull(summary, nameof(summary));
            await driveQuery.SaveReactionSummary(drive, fileId, summary);
        }

        /// <returns>The file's modified time, which clearing the summary moves</returns>
        public async Task<UnixTimeUtc> DeleteReactionSummary(StorageDrive drive, Guid fileId)
        {
            return await driveQuery.SaveReactionSummary(drive, fileId, null);
        }
/*
        private void HardDeleteThumbnailFile(StorageDrive drive, Guid fileId, string payloadKey, UnixTimeUtcUnique payloadUid, int width, int height)
        {
            Benchmark.Milliseconds(logger, nameof(HardDeleteThumbnailFile), () =>
            {
                //var fileName = tenantPathManager.GetThumbnailFileName(fileId, payloadKey, payloadUid, width, height);
                //var dir =  GetPayloadDirectory(drive, fileId, FilePart.Thumb);
                //var path = Path.Combine(dir, fileName);

                var path = _tenantPathManager.GetThumbnailDirectoryAndFileName(drive.Id, fileId, payloadKey, payloadUid, width, height);

                //if (s != path)
                //{
                //    logger.LogError($"HardDeleteThumbnailFile {path} != {s}");
                //    Debug.Assert(s != path);
                //}

                driveFileReaderWriter.DeleteFile(path);
            });
        }
*/
        /// <summary>
        /// Deletes the payload file and all associated thumbnails
        /// </summary>
        private async Task HardDeletePayloadFileAsync(StorageDrive drive, Guid fileId, PayloadDescriptor payloadDescriptor)
        {
            string payloadKey = payloadDescriptor.Key;
            UnixTimeUtcUnique payloadUid = payloadDescriptor.Uid;
            
            var pathAndFilename = _tenantPathManager.GetPayloadDirectoryAndFileName(drive.Id, fileId, payloadKey, payloadUid);

            if (await longTermPayloadStore.ExistsAsync(pathAndFilename))
            {
                await longTermPayloadStore.DeleteAsync(pathAndFilename);
            }
            else
            {
                logger.LogError("HardDeletePayloadFile -> source payload does not exist [{pathAndFilename}]", pathAndFilename);
            }

            foreach (var thumbnail in payloadDescriptor.Thumbnails)
            {
                //var thumbnailFileName = TenantPathManager.GetThumbnailFileName(fileId, payloadKey, payloadUid, thumbnail.PixelWidth, thumbnail.PixelHeight);
                //var dir = _tenantPathManager.GetPayloadDirectory(drive.Id, fileId);
                //var thumbnailFilenameAndPath = Path.Combine(dir, thumbnailFileName);
                var thumbnailFilenameAndPath = _tenantPathManager.GetThumbnailDirectoryAndFileName(drive.Id, fileId, payloadKey, payloadUid, thumbnail.PixelWidth, thumbnail.PixelHeight);

                if (await longTermPayloadStore.ExistsAsync(thumbnailFilenameAndPath))
                {
                    await longTermPayloadStore.DeleteAsync(thumbnailFilenameAndPath);
                }
                else
                {
                    logger.LogError("HardDeletePayloadFile -> Renaming Thumbnail: source thumbnail does not exist [{thumbnailFile}]",
                        thumbnailFilenameAndPath);
                }
            }
        }

        /// <summary>
        /// Deletes payloads <paramref name="file"/> has had, and their thumbnails, from the payload store: none when its
        /// payloads are remote, as the identity they came from stores them (a followed post on the feed drive), not this one
        /// </summary>
        public Task TryHardDeletePayloadsOf(StorageDrive drive, FileMetadata file, List<PayloadDescriptor> descriptors) =>
            file.PayloadsAreRemote ? Task.CompletedTask : TryHardDeleteCopiedPayloads(drive, file.File.FileId, descriptors);

        /// <summary>
        /// Deletes payloads, and their thumbnails, that this request stored itself: the rollback of a copy that never became
        /// the file's.  A file's own payloads go through <see cref="TryHardDeletePayloadsOf"/>, which knows when they're remote.
        /// </summary>
        public Task TryHardDeleteCopiedPayloads(StorageDrive drive, Guid fileId, List<PayloadDescriptor> descriptors)
        {
            return Task.Run(async () =>
            {
                foreach (var descriptor in descriptors)
                {
                    try
                    {
                        await HardDeletePayloadFileAsync(drive, fileId, descriptor);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Failed while deleting a payload");
                    }
                }
            });
        }

        /// <summary>
        /// Removes all traces of a file and deletes its record from the index
        /// </summary>
        public async Task HardDeleteAsync(StorageDrive drive, FileMetadata file, Guid? expectedVersionTag = null)
        {
            // First delete the DB header; a stale expectedVersionTag throws here, before any payload is touched
            await driveQuery.HardDeleteFileHeaderAsync(drive, new InternalDriveFileId(drive, file.File.FileId), expectedVersionTag);

            // If some files fail, they are simply orphaned
            if (file.Payloads is { Count: > 0 })
            {
                forgottenTasks.Add(TryHardDeletePayloadsOf(drive, file, file.Payloads));
            }
        }

        public async Task<bool> PayloadExistsOnDiskAsync(StorageDrive drive, Guid fileId, PayloadDescriptor descriptor)
        {
            var path = _tenantPathManager.GetPayloadDirectoryAndFileName(drive.Id, fileId, descriptor.Key, descriptor.Uid);
            var exists = await longTermPayloadStore.ExistsAsync(path);
            return exists;
        }

        public async Task<long> PayloadLengthAsync(StorageDrive drive, Guid fileId, PayloadDescriptor descriptor)
        {
            var path = _tenantPathManager.GetPayloadDirectoryAndFileName(drive.Id, fileId, descriptor.Key, descriptor.Uid);
            var bytes = await longTermPayloadStore.LengthAsync(path);
            return bytes;
        }


        public async Task<bool> ThumbnailExistsOnDiskAsync(StorageDrive drive, Guid fileId, PayloadDescriptor descriptor,
            ThumbnailDescriptor thumbnailDescriptor)
        {
            var path = _tenantPathManager.GetThumbnailDirectoryAndFileName(drive.Id, fileId, descriptor.Key, descriptor.Uid,
                thumbnailDescriptor.PixelWidth, thumbnailDescriptor.PixelHeight);

            return await longTermPayloadStore.ExistsAsync(path);
        }

        public async Task<long> ThumbnailLengthAsync(StorageDrive drive, Guid fileId, PayloadDescriptor descriptor, ThumbnailDescriptor thumbnailDescriptor)
        {
            var path = _tenantPathManager.GetThumbnailDirectoryAndFileName(drive.Id, fileId, descriptor.Key, descriptor.Uid,
                thumbnailDescriptor.PixelWidth, thumbnailDescriptor.PixelHeight);
            var bytes = await longTermPayloadStore.LengthAsync(path);
            return bytes;
        }

        public async Task<Stream> GetPayloadStreamAsync(StorageDrive drive, Guid fileId, PayloadDescriptor descriptor, FileChunk chunk = null)
        {
            var path = _tenantPathManager.GetPayloadDirectoryAndFileName(drive.Id, fileId, descriptor.Key, descriptor.Uid);

            try
            {
                logger.LogDebug("GetPayloadStreamAsync: {path}, start={start}, length={length}", path, chunk?.Start, chunk?.Length);
                return await longTermPayloadStore.OpenReadAsync(path, chunk?.Start ?? 0, chunk?.Length);
            }
            catch (Exception e)
            {
                var missing = await MissingFileOrNullAsync(path, e);
                if (missing != null)
                {
                    throw missing;
                }

                throw;
            }
        }


        /// <summary>
        /// Gets a read stream of the thumbnail
        /// </summary>
        public async Task<Stream> GetThumbnailStreamAsync(StorageDrive drive, Guid fileId, int width, int height, string payloadKey,
            UnixTimeUtcUnique payloadUid)
        {
            var path = _tenantPathManager.GetThumbnailDirectoryAndFileName(drive.Id, fileId, payloadKey, payloadUid, width, height);

            try
            {
                return await longTermPayloadStore.OpenReadAsync(path);
            }
            catch (Exception e)
            {
                var missing = await MissingFileOrNullAsync(path, e);
                if (missing != null)
                {
                    throw missing;
                }

                throw;
            }
        }

        /// <summary>
        /// The exception for "the file the header named is not there", or null when the read failed for
        /// some other reason -- in which case the caller rethrows and keeps the original stack.
        /// </summary>
        /// <remarks>
        /// Asked of the store rather than inferred from the exception, because the stores disagree about
        /// what a missing file throws -- disk raises <c>OdinSystemException</c> from
        /// <c>AssertFileExists</c>, S3 wraps everything in <c>DriveFileStoreException</c>. Only runs on
        /// the failure path, so the extra round trip costs nothing in the normal case.
        /// <para>
        /// Logged at Debug, not Error: whether a missing file is a fault depends on whether the payload
        /// moved on, which this layer cannot see. <c>DriveStorageServiceBase</c> decides, and says so.
        /// </para>
        /// </remarks>
        private async Task<Exception> MissingFileOrNullAsync(string path, Exception e)
        {
            if (await longTermPayloadStore.ExistsAsync(path))
            {
                logger.LogError(e, "Failed to read {path}", path);
                return null;
            }

            logger.LogDebug(e, "The file named by the header is not there: {path}", path);
            return new OdinFileHeaderHasCorruptPayloadException($"File is missing: {path}", e);
        }

        public async Task<List<RecipientTransferHistoryItem>> GetTransferHistory(Guid driveId, Guid fileId)
        {
            var list = await tableDriveTransferHistory.GetAsync(driveId, fileId);
            return list.Select(item => new RecipientTransferHistoryItem
                {
                    Recipient = item.remoteIdentityId,
                    LastUpdated = default,
                    LatestTransferStatus = (LatestTransferStatus)item.latestTransferStatus,
                    IsInOutbox = item.isInOutbox,
                    LatestSuccessfullyDeliveredVersionTag = item.latestSuccessfullyDeliveredVersionTag,
                    ReadByRecipientTimestampMs = item.isReadByRecipient.milliseconds
                }
            ).ToList();
        }


        /// <summary>Whether the file is stored as <paramref name="fileSystemType"/>, a miss confirmed (#2323)</summary>
        public async Task<bool> HeaderFileExists(StorageDrive drive, Guid fileId, FileSystemType fileSystemType) =>
            await GetServerFileHeader(drive, fileId, fileSystemType, confirmAMiss: true) != null;

        /// <summary>
        /// Moves the specified <param name="sourceFile"></param> to long term storage.
        /// Returns the full path of the desitnation file.
        /// </summary>
        public async Task CopyPayloadToLongTermAsync(StorageDrive drive, Guid targetFileId, PayloadDescriptor descriptor, string sourceFile,
            IDriveFileStore sourceStore)
        {
            var destinationFile = _tenantPathManager.GetPayloadDirectoryAndFileName(
                drive.Id,
                targetFileId,
                descriptor.Key,
                descriptor.Uid);

            await longTermPayloadStore.CopyFromAsync(sourceStore, sourceFile, destinationFile, descriptor.BytesWritten);

            logger.LogDebug("Payload: copied {sourceFile} to {destinationFile}", sourceFile, destinationFile);
        }

        /// <summary>
        /// Streams an incoming peer payload or thumbnail straight into long-term storage, bypassing the inbox
        /// staging folder entirely.
        /// </summary>
        /// <remarks>
        /// <paramref name="extension"/> is the staging-style extension the receive path already computed for the
        /// part (e.g. <c>"key-0.payload"</c> or <c>"key-0-10x20.thumb"</c>). The bytes are written under the
        /// (incoming) <paramref name="fileId"/> at exactly the location
        /// <see cref="TenantPathManager.GetPayloadDirectoryAndFileName"/> /
        /// <c>GetThumbnailDirectoryAndFileName</c> will later read from, so no copy is needed at commit time.
        /// Works for both disk- and S3-backed long-term storage (the long-term store handles the backend).
        /// </remarks>
        public async Task<Int64> WriteStreamDirectToLongTermAsync(StorageDrive drive, Guid fileId, string extension, Stream stream)
        {
            var dir = _tenantPathManager.GetPayloadDirectory(drive.Id, fileId);
            await longTermPayloadStore.EnsureDirectoryAsync(dir);

            var path = _tenantPathManager.GetLongTermPayloadDirectoryAndFileNameFromExtension(drive.Id, fileId, extension);
            var bytesWritten = await longTermPayloadStore.WriteStreamAsync(path, stream);

            // A payload/thumbnail is never legitimately zero bytes. A zero-byte write means the
            // incoming (non-seekable, forward-only) peer stream was already drained, typically because
            // an earlier attempt consumed it before a transient store error and the retry re-read an
            // empty stream. Committing the file header over an empty object leaves a permanently
            // unreadable payload: every subsequent read requests 'bytes=0-' and the store returns 416
            // RequestedRangeNotSatisfiable. Fail the transfer (HTTP 500 -> sender retries) instead of
            // persisting corruption.
            if (bytesWritten == 0)
            {
                throw new OdinSystemException(
                    $"Direct-to-long-term write produced 0 bytes for '{path}'. " +
                    "Refusing to commit an empty payload/thumbnail.");
            }

            logger.LogDebug("Payload streamed directly to long-term: {path} ({bytes} bytes)", path, bytesWritten);
            return bytesWritten;
        }

        /// <summary>
        /// Relocates a payload (and its thumbnails) within long-term storage from <paramref name="originFileId"/>
        /// to <paramref name="targetFileId"/>.
        /// </summary>
        /// <remarks>
        /// Used when a peer transfer streamed its payloads straight to long-term under the incoming fileId
        /// (see <see cref="WriteStreamDirectToLongTermAsync"/>) but processing then resolves it to an
        /// overwrite/update of an existing file whose fileId differs. Implemented as copy-then-delete within the
        /// long-term store (a local file copy on disk, a server-side copy on S3) because
        /// <see cref="IDriveFileStore"/> has no rename primitive.
        ///
        /// Note the destination CAN collide with an existing payload on the target file. The <c>uid</c> is unique
        /// per upload, but the peer receive path preserves the sender's descriptor, so a retransmitted transfer
        /// arrives carrying the same Key and Uid as the copy already committed and lands on the same object.
        /// The copy itself is harmless (identical bytes); what must not follow is a "delete the replaced payload"
        /// cleanup keyed on the same Key and Uid. See <see cref="PayloadStorage.ExcludeStillLive"/>.
        /// </remarks>
        public async Task MovePayloadWithinLongTermAsync(StorageDrive drive, Guid originFileId, Guid targetFileId,
            PayloadDescriptor descriptor)
        {
            var source = new PayloadToCopy(new InternalDriveFileId(drive.Id, originFileId), descriptor);
            foreach (var (sourcePath, destPath, bytes) in GetStoredPaths(source, new InternalDriveFileId(drive.Id, targetFileId), descriptor))
            {
                await longTermPayloadStore.CopyFromAsync(longTermPayloadStore, sourcePath, destPath, bytes);
                await longTermPayloadStore.DeleteAsync(sourcePath);
                logger.LogDebug("Payload moved within long-term: {sourcePath} -> {destPath}", sourcePath, destPath);
            }
        }

        /// <summary>
        /// Copies a stored payload and its thumbnails to another file, on any drive: a local file copy on disk, a
        /// server-side copy on S3, in parts for a large one. <paramref name="descriptor"/> is the new file's, whose
        /// thumbnails are the source's.
        /// </summary>
        public async Task CopyPayloadWithinLongTermAsync(PayloadToCopy source, InternalDriveFileId target, PayloadDescriptor descriptor)
        {
            foreach (var (sourcePath, destPath, bytes) in GetStoredPaths(source, target, descriptor))
            {
                await longTermPayloadStore.CopyFromAsync(longTermPayloadStore, sourcePath, destPath, bytes);
            }
        }

        /// <summary>
        /// Where a stored payload and each of its thumbnails are, their size, and where they go in <paramref name="target"/>
        /// </summary>
        private IEnumerable<(string sourcePath, string destPath, long bytes)> GetStoredPaths(PayloadToCopy source, InternalDriveFileId target,
            PayloadDescriptor descriptor)
        {
            var (from, stored, _) = source;
            yield return (
                _tenantPathManager.GetPayloadDirectoryAndFileName(from.DriveId, from.FileId, stored.Key, stored.Uid),
                _tenantPathManager.GetPayloadDirectoryAndFileName(target.DriveId, target.FileId, descriptor.Key, descriptor.Uid),
                stored.BytesWritten);

            foreach (var thumb in stored.Thumbnails ?? [])
            {
                yield return (
                    _tenantPathManager.GetThumbnailDirectoryAndFileName(from.DriveId, from.FileId, stored.Key, stored.Uid,
                        thumb.PixelWidth, thumb.PixelHeight),
                    _tenantPathManager.GetThumbnailDirectoryAndFileName(target.DriveId, target.FileId, descriptor.Key, descriptor.Uid,
                        thumb.PixelWidth, thumb.PixelHeight),
                    thumb.BytesWritten);
            }
        }

        public async Task CopyThumbnailToLongTermAsync(StorageDrive drive, Guid targetFileId, string sourceThumbnailFilePath,
            PayloadDescriptor payloadDescriptor,
            ThumbnailDescriptor thumbnailDescriptor,
            IDriveFileStore sourceStore)
        {
            var payloadKey = payloadDescriptor.Key;

            TenantPathManager.AssertValidPayloadKey(payloadKey);
            var destinationFile = _tenantPathManager.GetThumbnailDirectoryAndFileName(drive.Id, targetFileId, payloadKey,
                payloadDescriptor.Uid,
                thumbnailDescriptor.PixelWidth, thumbnailDescriptor.PixelHeight);

            await longTermPayloadStore.CopyFromAsync(sourceStore, sourceThumbnailFilePath, destinationFile,
                thumbnailDescriptor.BytesWritten);
            logger.LogDebug("Thumbnail: moved {sourceThumbnailFilePath} to {destinationFile}",
                sourceThumbnailFilePath, destinationFile);

        }

        /// <param name="confirmAMiss">For a write: a cached "no such file" is read again past the cache
        /// (<see cref="DriveQuery.GetFileHeaderAsync(StorageDrive, Guid, FileSystemType, bool)"/>)</param>
        public Task<ServerFileHeader> GetServerFileHeader(StorageDrive drive, Guid fileId, FileSystemType fileSystemType,
            bool confirmAMiss = false) =>
            driveQuery.GetFileHeaderAsync(drive, fileId, fileSystemType, confirmAMiss);
    }
}