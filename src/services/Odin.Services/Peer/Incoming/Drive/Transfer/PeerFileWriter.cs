using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Time;
using Odin.Core.Util;
using Odin.Services.Apps;
using Odin.Services.Authorization.Acl;
using Odin.Services.Base;
using Odin.Services.DataSubscription;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Drives.Management;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Incoming.Drive.Transfer.InboxStorage;
using Odin.Services.Apps.Platform;

namespace Odin.Services.Peer.Incoming.Drive.Transfer
{
    //TODO: this should be split into a file writer for comments and a file writer for standard files.

    /// <summary>
    /// Handles the process of writing a file from temp storage to long-term storage
    /// </summary>
    public class PeerFileWriter(ILogger logger, FileSystemResolver fileSystemResolver, IDriveManager driveManager, FeedWriter feedWriter)
    {
        /// <summary>
        /// The version tag the last <see cref="HandleFile"/> left the recipient's copy with, for its sender's next change
        /// to name; null for a feed item
        /// </summary>
        public Guid? VersionTagWritten { get; private set; }

        public async Task<(bool success, List<PayloadDescriptor> payloads)> HandleFile(InternalDriveFileId file,
            IDriveFileSystem fs,
            KeyHeader decryptedKeyHeader,
            OdinId sender,
            EncryptedRecipientTransferInstructionSet encryptedRecipientTransferInstructionSet,
            IOdinContext odinContext,
            StagingArea sourceArea,
            WriteSecondDatabaseRowBase markComplete = null,
            FileMetadata metadataOverride = null)
        {
            var fileSystemType = encryptedRecipientTransferInstructionSet.FileSystemType;
            var transferFileType = encryptedRecipientTransferInstructionSet.TransferFileType;

            var drive = await driveManager.GetDriveAsync(file.DriveId);

            // TODO:INBOX Delete this fallback block (keep only metadata = metadataOverride) once no pre-upgrade
            // peer-transfer items remain in any inbox.
            // New inbox items carry the metadata on the inbox row (metadataOverride); they staged nothing on disk.
            // Legacy/in-flight items (queued before the metadata moved onto the row) still have a .metadata file in
            // the staging folder, so fall back to reading it. This is the dual-read transition.
            FileMetadata metadata = metadataOverride;
            if (metadata == null && sourceArea != StagingArea.Inbox)
            {
                // Only a pre-upgrade inbox item has its metadata in a file; every other caller passes it (#2223).
                // This guard goes together with the fallback below.
                throw new OdinSystemException($"metadataOverride is required outside StagingArea.Inbox (file {file}, source {sourceArea})");
            }

            if (metadata == null)
            {
                var metadataMs = await PerformanceCounter.MeasureExecutionTime("PeerFileWriter HandleFile ReadTempFile", async () =>
                {
                    await using var stream = await fs.Storage.OpenTempFileForReadingAsync(file,
                        MultipartHostTransferParts.Metadata.ToString().ToLower(), sourceArea, odinContext);

                    metadata = await OdinSystemSerializer.Deserialize<FileMetadata>(stream);

                    if (null == metadata)
                    {
                        logger.LogError("Metadata file (File:{file} on DriveId:{driveID}) could not be deserialized ",
                            file.FileId,
                            file.DriveId);
                        throw new OdinFileWriteException("Metadata could not be deserialized");
                    }
                });

                logger.LogDebug("Get metadata from temp file and deserialize: {ms} ms", metadataMs);
            }

            var isCollaborationChannel = drive.IsCollaborationDrive();
            var targetAcl = await IncomingFileAcl.ForIncomingFileAsync(fileSystemResolver, fileSystemType, metadata,
                isCollaborationChannel, encryptedRecipientTransferInstructionSet.OriginalAcl, odinContext);

            // A member's new file, shared with their circles
            if (fileSystemType != FileSystemType.Comment && drive.IsSelectiveShare &&
                encryptedRecipientTransferInstructionSet.Shares is { Count: > 0 })
            {
                SelectiveShareDrives.LiftForShares(targetAcl);
            }

            var serverMetadata = new ServerMetadata()
            {
                FileSystemType = fileSystemType,
                AllowDistribution = isCollaborationChannel,
                AccessControlList = targetAcl,
            };

            metadata!.SenderOdinId = sender; //in a collab channel this is not the right sender;
            switch (transferFileType)
            {
                case TransferFileType.Normal:
                    return await StoreNormalFileLongTermAsync(fs, file, decryptedKeyHeader, metadata, serverMetadata,
                        encryptedRecipientTransferInstructionSet, odinContext, sourceArea, markComplete);

                case TransferFileType.EncryptedFileForFeed:
                case TransferFileType.EncryptedFileForFeedViaTransit:
                    return await StoreEncryptedFeedFile(fs, file, decryptedKeyHeader, metadata,
                        odinContext, markComplete);

                default:
                    throw new OdinFileWriteException($"Invalid TransferFileType: {transferFileType}");
            }
        }

        public async Task<bool> DeleteFile(IDriveFileSystem fs, TransferInboxItem item, IOdinContext odinContext,
            WriteSecondDatabaseRowBase markComplete)
        {
            logger.LogDebug("[DeleteFlow] PeerFileWriter.DeleteFile -> looking up gtid:{gtid} driveId:{driveId} sender:{sender}",
                item.GlobalTransitId, item.DriveId, item.Sender);

            var clientFileHeader = await fs.Query.GetFileByGlobalTransitId(item.DriveId, item.GlobalTransitId, odinContext, confirmAMiss: true);

            if (clientFileHeader == null)
            {
                // Benign: a delete request for a file we don't have (already deleted, or never
                // received). It's an idempotent no-op, not an error. Log at warning; the
                // OdinFileWriteException is handled in PeerInboxProcessor, which drops the item from
                // the inbox (DeleteFromInbox).
                logger.LogWarning(
                    "[DeleteFlow] PeerFileWriter.DeleteFile -> Cannot find the metadata file (global transit id:{globalTransitId} on DriveId:{driveId}) was not found",
                    item.GlobalTransitId, item.DriveId);
                throw new OdinFileWriteException("Missing file by global transit id while file while processing delete request in inbox");
            }

            var file = new InternalDriveFileId()
            {
                FileId = clientFileHeader.FileId,
                DriveId = item.DriveId,
            };

            logger.LogDebug("[DeleteFlow] PeerFileWriter.DeleteFile -> resolved fileId:{fileId} for gtid:{gtid}; soft-deleting",
                file.FileId, item.GlobalTransitId);

            var result = await fs.Storage.SoftDeleteLongTermFile(file, odinContext, markComplete) != null;

            logger.LogDebug("[DeleteFlow] PeerFileWriter.DeleteFile -> soft-delete returned {result} for fileId:{fileId} gtid:{gtid}",
                result, file.FileId, item.GlobalTransitId);

            return result;
        }

        public async Task<bool> MarkFileAsRead(IDriveFileSystem fs, TransferInboxItem item, IOdinContext odinContext,
            WriteSecondDatabaseRowBase markComplete)
        {
            var header = await fs.Query.GetFileByGlobalTransitId(item.DriveId,
                item.GlobalTransitId,
                odinContext,
                excludePreviewThumbnail: false,
                includeTransferHistory: true,
                confirmAMiss: true);

            if (null == header)
            {
                throw new OdinFileWriteException($"No file found with specified global transit Id ({item.GlobalTransitId}) " +
                                                 $"on driveId({item.DriveId}) (this should have been detected before adding this item to the inbox)");
            }

            if (header.FileState == FileState.Deleted)
            {
                logger.LogDebug("MarkFileAsRead -> Attempted to mark a deleted file as read");
            }

            var file = new InternalDriveFileId()
            {
                FileId = header.FileId,
                DriveId = item.DriveId
            };

            return await MarkReadByAsync(fs, file, item.Sender, odinContext, markComplete);
        }

        /// <summary>Says on <paramref name="file"/>'s transfer history that <paramref name="reader"/> has read it, now</summary>
        internal static Task<bool> MarkReadByAsync(IDriveFileSystem fs, InternalDriveFileId file, OdinId reader, IOdinContext odinContext,
            WriteSecondDatabaseRowBase markComplete) =>
            fs.Storage.UpdateTransferHistory(file, reader,
                new UpdateTransferHistoryData { ReadByRecipientTimestamp = UnixTimeUtc.Now().milliseconds, IsInOutbox = false },
                odinContext, markComplete);

        private async Task<(bool success, List<PayloadDescriptor> payloads)> WriteNewFile(IDriveFileSystem fs, InternalDriveFileId file,
            KeyHeader keyHeader,
            FileMetadata metadata, ServerMetadata serverMetadata, bool ignorePayloads, IOdinContext odinContext,
            StagingArea sourceArea, WriteSecondDatabaseRowBase markComplete)
        {
            bool success = false;
            List<PayloadDescriptor> payloads = [];
            var ms = await PerformanceCounter.MeasureExecutionTime("PeerFileWriter WriteNewFile", async () =>
            {
                metadata.TransitCreated = UnixTimeUtc.Now().milliseconds;
                // Its sender's write, which their next change goes by (docs/file-access.md, "Changing a file you sent")
                var versionTag = DriveFileUtility.CreateVersionTag();
                serverMetadata.SendersWrite = SentFileChanges.SendersWriteOf((OdinId)metadata.SenderOdinId, metadata.VersionTag.GetValueOrDefault(),
                    versionTag);
                (success, payloads) = await fs.Storage.CommitNewFile(file, keyHeader, metadata,
                    serverMetadata, ignorePayloads, odinContext, useThisVersionTag: versionTag, markComplete: markComplete,
                    sourceArea: sourceArea);
                VersionTagWritten = versionTag;
            });

            logger.LogDebug("Handle file->CommitNewFile: {ms} ms", ms);
            return (success, payloads);
        }


        private async Task<(bool success, List<PayloadDescriptor> payloads)> UpdateExistingFile(IDriveFileSystem fs,
            InternalDriveFileId sourceFile, InternalDriveFileId targetFile,
            KeyHeader keyHeader,
            FileMetadata metadata, ServerMetadata serverMetadata, IOdinContext odinContext,
            StagingArea sourceArea, WriteSecondDatabaseRowBase markComplete, Guid versionTag)
        {
            bool success = false;
            List<PayloadDescriptor> payloads = [];
            await PerformanceCounter.MeasureExecutionTime("PeerFileWriter UpdateExistingFile", async () =>
            {
                //note: we also update the key header because it might have been changed by the sender

                // OverwriteFile copies no payloads for metadata whose payloads are remote, and deletes the replaced ones
                // per the stored header (#2108)
                (success, payloads) = await fs.Storage.OverwriteFile(sourceFile, targetFile, keyHeader, metadata, serverMetadata,
                    ignorePayload: false,
                    odinContext, markComplete, sourceArea: sourceArea, useThisVersionTag: versionTag,
                    changedByPeer: true);
            });

            return (success, payloads);
        }

        /// <summary>
        /// Stores a long-term file or overwrites an existing long-term file if a global transit id was set
        /// </summary>
        private async Task<(bool success, List<PayloadDescriptor> payloads)> StoreNormalFileLongTermAsync(IDriveFileSystem fs,
            InternalDriveFileId file, KeyHeader keyHeader,
            FileMetadata newMetadata, ServerMetadata serverMetadata,
            EncryptedRecipientTransferInstructionSet encryptedRecipientTransferInstructionSet, IOdinContext odinContext,
            StagingArea sourceArea, WriteSecondDatabaseRowBase markComplete)
        {
            var ignorePayloads = newMetadata.PayloadsAreRemote;
            var targetDriveId = file.DriveId;

            if (newMetadata.GlobalTransitId.HasValue == false)
            {
                throw new OdinClientException("Must have a global transit id to write peer.", OdinClientErrorCode.InvalidFile);
            }

            // A file sent again changes it, found by the server, not as the sender, who may only write it
            // (docs/file-access.md, "Changing a file you sent").  A comment is its author's to send again
            // (DriveStorageServiceBase checks the author and the share)
            var drive = await driveManager.GetDriveAsync(targetDriveId);
            var stored = await fs.Query.GetServerFileHeaderByGlobalTransitIdSkippingFileAcl(targetDriveId,
                             newMetadata.GlobalTransitId.GetValueOrDefault(), odinContext, confirmAMiss: true)
                         ?? (newMetadata.AppData.UniqueId is { } uniqueId
                             ? await fs.Query.GetServerFileHeaderByClientUniqueIdSkippingFileAcl(targetDriveId, uniqueId, odinContext,
                                 confirmAMiss: true)
                             : null);

            if (stored == null)
            {
                return await WriteNewFile(fs, file, keyHeader, newMetadata, serverMetadata, ignorePayloads, odinContext, sourceArea,
                    markComplete);
            }

            // A copy its recipient has deleted stays deleted, and the sender of that file again is told so, as of its
            // update (PeerFileUpdateWriter; docs/file-access.md, "Changing a file you sent").  Another file naming a unique
            // id a tombstone kept isn't that one sent again: it goes on to be refused as any file its sender may not change
            if (stored.FileMetadata.FileState == FileState.Deleted && stored.FileMetadata.GlobalTransitId == newMetadata.GlobalTransitId)
            {
                return await SentFileChanges.RefuseForDeletedCopyAsync(fs, file, newMetadata.Payloads, markComplete, odinContext);
            }

            var sender = (OdinId)newMetadata.SenderOdinId;
            var sendersVersionTag = newMetadata.VersionTag.GetValueOrDefault();
            var (writeContext, alreadyLanded) = await SentFileChanges.PrepareChangeAsync(fs, drive, stored, sender,
                memberMayUseShares: false, sendersVersionTag, encryptedRecipientTransferInstructionSet.ExpectedVersionTag, odinContext);
            if (alreadyLanded)
            {
                // The tag their write gave it, not the file's now: they may not have read another's change since
                VersionTagWritten = stored.ServerMetadata.SendersWrite.VersionTag;
                return await SentFileChanges.AlreadyDeliveredAsync(fs, file, newMetadata.Payloads, markComplete, odinContext);
            }

            // Shares sent with it would be checked as a new file's and written to the incoming file id
            if (encryptedRecipientTransferInstructionSet.Shares is { Count: > 0 })
            {
                throw new OdinClientException("A file sent again keeps its shares: a member sends shares only with a new file",
                    OdinClientErrorCode.ArgumentError);
            }

            // What an update keeps: encrypted or not, its data source, and a client-locked file's key header with a new IV
            DriveStorageServiceBase.AssertSameEncryption(stored, newMetadata);
            DriveStorageServiceBase.AssertSameDataSource(stored, newMetadata);
            if (newMetadata.IsEncrypted)
            {
                // A Server Share deposit the request can open is the server's own first, as a read, and the overwrite's own
                // load, would make it: then an unsealed change fits it as any server-locked file's, and this check sees the
                // header the overwrite does (docs/server-share-sealed-arrivals-plan.md, step 1b)
                await fs.Storage.ConvertDepositsAsync(drive, [stored], odinContext);

                // On a Server Share drive, sealed under the IV the stored key header has, it is the file as it was sent
                // before, its sender's own change having kept its key header (an archival status, say): nothing was
                // encrypted anew, so there is no IV to rotate, only whose key header it replaces.  As before its
                // sender's server sealed it, when it came unsealed and no IV was asked of it.  A zero-knowledge drive's
                // file, and a comment, keep the rule of an update
                if (!drive.IsZeroKnowledge && keyHeader is ClientLockedKeyHeader { IsSealed: true } &&
                    stored.EncryptedKeyHeader?.Iv is { } storedIv && ByteArrayUtil.EquiByteArrayCompare(keyHeader.Iv, storedIv))
                {
                    ZkDriveFiles.AssertMayReplace(stored, keyHeader, writeContext);
                }
                else
                {
                    ZkDriveFiles.AssertFitsUpdate(stored, keyHeader, writeContext);
                }
            }

            // The tag the header write replaces, which its SQL checks again, and the one it gives the file
            newMetadata.VersionTag = stored.FileMetadata.VersionTag;
            var versionTag = DriveFileUtility.CreateVersionTag();
            serverMetadata.SendersWrite = SentFileChanges.SendersWriteOf(sender, sendersVersionTag, versionTag);

            //note: we also update the key header because it might have been changed by the sender
            VersionTagWritten = versionTag;
            return await UpdateExistingFile(fs, file, stored.FileMetadata.File, keyHeader, newMetadata, serverMetadata,
                writeContext, sourceArea, markComplete, versionTag);
        }


        private async Task<(bool success, List<PayloadDescriptor> payloads)> StoreEncryptedFeedFile(IDriveFileSystem fs, InternalDriveFileId file,
            KeyHeader keyHeader,
            FileMetadata newMetadata, IOdinContext odinContext,
            WriteSecondDatabaseRowBase markComplete)
        {
            // Rules:
            // You must have a global transit id to write to the feed drive
            // We never allow uniqueId for the feed drive
            newMetadata.AppData.UniqueId = null;

            if (newMetadata.GlobalTransitId.HasValue == false)
            {
                throw new OdinClientException("Must have a global transit id to write to the feed drive.", OdinClientErrorCode.InvalidFile);
            }

            var header = await fs.Query.GetFileByGlobalTransitId(file.DriveId, newMetadata.GlobalTransitId.GetValueOrDefault(), odinContext,
                confirmAMiss: true);


            if (header == null)
            {
                await feedWriter.WriteNewFileToFeedDriveAsync(keyHeader, newMetadata, odinContext);

                logger.LogDebug("{method} -> markComplete {message}", 
                    nameof(StoreEncryptedFeedFile),
                    markComplete == null ? "is not configured" : "will be called");
                
                if (markComplete != null)
                {
                    int n = await markComplete.ExecuteAsync();
                    if (n != 1)
                        throw new OdinSystemException("Hum, unable to mark the inbox record as completed, aborting");
                }

                return (success: true, payloads: []);
            }

            header.AssertFileIsActive();
            // On a collaborative channel the host delivers every member's edit, so the sender is still the host
            header.AssertOriginalSender((OdinId)newMetadata.SenderOdinId);

            newMetadata.VersionTag = header.FileMetadata.VersionTag;

            //Update existing file
            var targetFile = new InternalDriveFileId()
            {
                FileId = header.FileId,
                DriveId = FeedApp.FeedDrive.Alias
            };

            //Update the reaction preview first since the overwrite method; uses what's on disk
            // we call both of these here because this 'special' feed item hack method for collabgroups
            await fs.Storage.UpdateReactionSummary(targetFile, newMetadata.ReactionPreview,
                odinContext); // XXX Ideally this should be part of the DB transaction... but alas! 

            await feedWriter.ReplaceFileMetadataOnFeedDrive(header.FileId,
                newMetadata,
                odinContext,
                expectedSender: (OdinId)newMetadata.SenderOdinId,
                keyHeader: keyHeader);

            logger.LogDebug("{method} -> markComplete {message}", 
                nameof(StoreEncryptedFeedFile),
                markComplete == null ? "is not configured" : "will be called");
            
            //note: we also update the key header because it might have been changed by the sender
            if (markComplete != null)
            {
                int n = await markComplete.ExecuteAsync();
                if (n != 1)
                    throw new OdinSystemException("Hum, unable to mark the inbox record as completed, aborting");
            }

            return (success: true, payloads: []);

            // return await UpdateExistingFile(fs, tempFile, targetFile, keyHeader, newMetadata, serverMetadata, ignorePayloads: true,
            //     odinContext, markComplete);
        }
    }
}