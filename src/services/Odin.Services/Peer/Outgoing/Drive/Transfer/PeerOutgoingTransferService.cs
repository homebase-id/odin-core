using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Storage.Database.Identity.Abstractions;
using Odin.Core.Time;
using Odin.Services.AppNotifications.Push;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Background;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Contacts;
using Odin.Services.Drives;
using Odin.Services.Drives.Shares;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Connections;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Keys;
using Odin.Services.Peer.Incoming.Drive.Transfer.FileUpdate;
using Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox;
using Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox.Files;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Services.Util;
using Odin.Services.Apps.Platform;

namespace Odin.Services.Peer.Outgoing.Drive.Transfer
{
    public class PeerOutgoingTransferService(
        PeerOutbox peerOutbox,
        IOdinHttpClientFactory odinHttpClientFactory,
        TenantContext tenantContext,
        CircleNetworkService circleNetworkService,
        IDriveManager driveManager,
        FileSystemResolver fileSystemResolver,
        ILogger<PeerOutgoingTransferService> logger,
        IBackgroundServiceNotifier<PeerOutboxProcessorBackgroundService> backgroundServiceNotifier,
        PushNotificationService pushNotificationService,
        ContactKeysService contactKeysService,
        OdinConfiguration odinConfiguration)
        : PeerServiceBase(odinHttpClientFactory, circleNetworkService, fileSystemResolver, odinConfiguration)
    {
        public const int MaxRecipientCount = 1000;

        /// <summary>
        /// The most recipients one file may be sent to, or told to delete
        /// </summary>
        public static void AssertRecipientCount(int count) =>
            OdinValidationUtils.AssertIsTrue(count <= MaxRecipientCount, $"max recipients is {MaxRecipientCount}");

        /// <summary>
        /// What sending or updating a file on <paramref name="recipients"/> needs.  The upload and update writers ask it
        /// before they store anything, so a refused send leaves no file behind (#2155).  <see cref="SendFile"/> asks it again
        /// for its other callers (feed distribution, Shamir); <see cref="UpdateFile"/>, called only by the update writer,
        /// asks it again so it never depends on that.
        /// </summary>
        public static void AssertMaySendTo(IReadOnlyCollection<OdinId> recipients, OdinId tenant, IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Write);
            AssertValidRecipients(recipients, tenant);
        }

        /// <summary>
        /// A list of recipients for one file: valid, not the sender, at most <see cref="MaxRecipientCount"/>, and each named
        /// once, as each gets one outbox item and one answer
        /// </summary>
        public static void AssertValidRecipients(IReadOnlyCollection<OdinId> recipients, OdinId tenant)
        {
            OdinValidationUtils.AssertValidRecipientList(recipients, allowEmpty: true, tenant: tenant);
            AssertRecipientCount(recipients.Count);
            OdinValidationUtils.AssertIsTrue(recipients.Distinct().Count() == recipients.Count, "a recipient is named twice");
        }

        /// <summary>
        /// Sends <paramref name="transientFile"/>, just stored on the transient drive to be sent, through <paramref name="send"/>,
        /// and deletes it when the outbox didn't get it: no recipient was queued, or the send threw.  Only the outbox removes
        /// a transient file, once it is sent, so one it never got stayed for good, and its uniqueId refused the next send of
        /// the same file (#2158).  The answer, or the exception, is the send's, unchanged.
        /// </summary>
        public async Task<Dictionary<string, TransferStatus>> SendFromTransientDriveAsync(InternalDriveFileId transientFile,
            IDriveFileSystem fileSystem, Func<Task<Dictionary<string, TransferStatus>>> send, IOdinContext odinContext)
        {
            // It hard-deletes what it is given: never a file on any other drive
            OdinValidationUtils.AssertIsTrue(SystemDriveConstants.IsTransientTempDrive(transientFile.DriveId),
                "only a file on the transient drive is sent from it");

            Dictionary<string, TransferStatus> status = null;
            try
            {
                return status = await send();
            }
            finally
            {
                if (status?.ContainsValue(TransferStatus.Enqueued) != true)
                {
                    try
                    {
                        // A send that threw may have queued some recipients first: the outbox removes the file once it is
                        // done with each of their items
                        if (!await peerOutbox.HasAnyItemForFileAsync(transientFile))
                        {
                            await fileSystem.Storage.HardDeleteLongTermFile(transientFile, odinContext);
                        }
                    }
                    catch (Exception e)
                    {
                        // Error: the file stays, and its uniqueId refuses the next send of the same file
                        logger.LogError(e, "Could not delete transient file {file}, which no recipient was queued for", transientFile);
                    }
                }
            }
        }

        private readonly FileSystemResolver _fileSystemResolver = fileSystemResolver;

        /// <summary>
        /// Sends the specified file
        /// </summary>
        /// <returns></returns>
        /// <param name="shares">A member's shares for the file they add to a peer's Private Share drive, sent on with it.</param>
        /// <param name="expectedVersionTag">For a file sent from the transient drive, the version tag of the recipient's copy
        /// it changes, as the client named it.</param>
        /// <param name="tellSendersClient">A client's upload sent from the transient drive, which keeps it no copy: its
        /// client hears how it went (<see cref="PeerSendResultNotification"/>)</param>
        public async Task<Dictionary<string, TransferStatus>> SendFile(InternalDriveFileId internalFile,
            TransitOptions options, TransferFileType transferFileType, FileSystemType fileSystemType,
            IOdinContext odinContext,
            DataSource overrideDataSource = null,
            List<ShareRequest> shares = null,
            Guid? expectedVersionTag = null,
            bool tellSendersClient = false)
        {
            AssertMaySendTo(options.Recipients.ToOdinIdList(), tenantContext.HostOdinId, odinContext);

            var sfo = new FileTransferOptions()
            {
                TransferFileType = transferFileType,
                FileSystemType = fileSystemType
            };

            var priority = options.Priority switch
            {
                OutboxPriority.High => 1000,
                OutboxPriority.Medium => 2000,
                _ => 3000
            };

            var (outboxStatus, outboxItems) = await CreateOutboxItems(internalFile, options, sfo, odinContext, priority,
                overrideDataSource, tellSendersClient);
            foreach (var item in outboxItems)
            {
                item.State.TransferInstructionSet.Shares = shares;
                item.State.TransferInstructionSet.ExpectedVersionTag = expectedVersionTag;
            }

            //TODO: change this to a batch update of the transfer history
            foreach (var item in outboxItems)
            {
                var fs = _fileSystemResolver.ResolveFileSystem(item.State.TransferInstructionSet.FileSystemType);
                await fs.Storage.InitiateTransferHistoryAsync(internalFile, item.Recipient, odinContext);
                await peerOutbox.AddItemAsync(item, useUpsert: true);
            }

            await ProcessOutboxNow();

            return outboxStatus;
        }

        /// <summary>
        /// Sends <paramref name="file"/>, already stored on a drive, to <paramref name="options"/>' recipients, through the
        /// send its upload goes through (<see cref="SendFile"/>): again to a recipient whose server refused it (its key
        /// sealed to an out-of-date public key, say), or to one it was not sent to.  It asks what that upload is asked, Write
        /// on the drive and all that <see cref="SendFile"/> asks, and each recipient's transfer history goes back to "in the
        /// outbox".  Never a file on the transient drive, which the outbox removes once the write that staged it has sent it.
        /// </summary>
        public async Task<Dictionary<string, TransferStatus>> SendStoredFileAsync(InternalDriveFileId file, TransitOptions options,
            IDriveFileSystem fileSystem, IOdinContext odinContext)
        {
            OdinValidationUtils.AssertIsTrue(!SystemDriveConstants.IsTransientTempDrive(file.DriveId),
                "a file on the transient drive is sent by the write that stages it");
            OdinValidationUtils.AssertValidRecipientList(options.Recipients, allowEmpty: false, tenant: tenantContext.HostOdinId);

            var header = await fileSystem.Storage.GetServerFileHeaderForWriting(file, odinContext);
            if (header?.FileMetadata.FileState != FileState.Active)
            {
                throw new OdinClientException($"No such file {file.FileId}", OdinClientErrorCode.FileNotFound);
            }

            // Asked here, where the caller hears it: the outbox would only record it for each recipient
            if (!header.ServerMetadata.AllowDistribution)
            {
                throw new OdinClientException("The file does not allow distribution", OdinClientErrorCode.InvalidFile);
            }

            // A recipient knows a file it is sent by its global transit id, which one stored before every upload got one
            // lacks; an update that sends refuses it too (#2160)
            if (header.FileMetadata.GlobalTransitId == null)
            {
                throw new OdinClientException("A file with no global transit id can't be sent", OdinClientErrorCode.InvalidFile);
            }

            return await SendFile(file, options, TransferFileType.Normal, header.ServerMetadata.FileSystemType, odinContext);
        }

        public async Task ProcessOutboxNow()
        {
            logger.LogDebug("Processing outbox now called");
            await backgroundServiceNotifier.NotifyWorkAvailableAsync();
        }

        /// <summary>
        /// Updates a remote file
        /// </summary>
        public async Task<Dictionary<string, TransferStatus>> UpdateFile(InternalDriveFileId sourceFile,
            KeyHeader keyHeader,
            FileIdentifier file,
            UploadManifest manifest,
            List<OdinId> recipients,
            Guid newVersionTag,
            FileSystemType fileSystemType,
            AppNotificationOptions notificationOptions,
            UpdateLocale updateLocale,
            IOdinContext odinContext,
            bool isEncrypted,
            DataSource overrideDataSource = null,
            Guid? expectedVersionTag = null,
            IReadOnlyDictionary<string, EncryptedKeyHeader> sealedFor = null)
        {
            AssertMaySendTo(recipients, tenantContext.HostOdinId, odinContext);

            var request = new UpdateRemoteFileRequest()
            {
                File = file,
                Manifest = manifest,
                NewVersionTag = newVersionTag,
                ExpectedVersionTag = expectedVersionTag,
                AppNotificationOptions = notificationOptions,
                UpdateLocale = updateLocale
            };

            var priority = 100;

            var (outboxStatus, outboxItems) = await CreateUpdateOutboxItemsAsync(
                sourceFile,
                keyHeader,
                request,
                recipients,
                priority,
                fileSystemType,
                updateLocale,
                odinContext,
                overrideDataSource,
                sealedFor,
                isEncrypted);

            //TODO: change this to a batch update of the transfer history
            foreach (var item in outboxItems)
            {
                if (!item.State.IsTransientFile)
                {
                    var fs = _fileSystemResolver.ResolveFileSystem(item.State.TransferInstructionSet.FileSystemType);
                    await fs.Storage.InitiateTransferHistoryAsync(sourceFile, item.Recipient, odinContext);
                }

                await peerOutbox.AddItemAsync(item, useUpsert: true);
            }

            await backgroundServiceNotifier.NotifyWorkAvailableAsync();

            return outboxStatus;
        }

        /// <summary>
        /// Asks <paramref name="recipients"/> to delete the file they hold under <paramref name="remoteGlobalTransitIdFileIdentifier"/>,
        /// as <see cref="AssertCanTellRecipientsToDelete"/> allows.  With <paramref name="expectedVersionTag"/>, for one recipient,
        /// only while their file is still that version, and the outcome is told to the caller's client
        /// (<see cref="PeerSendResultNotification"/>), as for a member's update.
        /// </summary>
        public async Task<Dictionary<string, DeleteLinkedFileStatus>> SendDeleteFileRequest(
            GlobalTransitIdFileIdentifier remoteGlobalTransitIdFileIdentifier,
            FileTransferOptions fileTransferOptions,
            IEnumerable<string> recipients,
            IOdinContext odinContext,
            Guid? expectedVersionTag = null)
        {
            var recipientList = recipients.ToOdinIdList().Distinct().ToList();
            if (recipientList.Count > 0)
            {
                AssertCanTellRecipientsToDelete(fileTransferOptions.FileSystemType, odinContext);
            }

            if (expectedVersionTag is { } expected)
            {
                // Each recipient's copy has a version of its own, so a delete naming one is for one recipient
                OdinValidationUtils.AssertNotEmptyGuid(expected, nameof(expectedVersionTag));
                OdinValidationUtils.AssertIsTrue(recipientList.Count == 1, "A delete naming a version is for one recipient");
            }

            return await EnqueueDeletesByGlobalTransitIdAsync(remoteGlobalTransitIdFileIdentifier, fileTransferOptions, recipientList,
                odinContext, expectedVersionTag);
        }

        /// <summary>
        /// A channel's deleted post (<paramref name="header"/>, sent with a global transit id), reaching its followers' copies
        /// on their feed drives: the channel's own distribution, which asks no more of the caller than the delete it follows
        /// did.  Only ever a feed drive's copy, so it is no way around <see cref="AssertCanTellRecipientsToDelete"/>.
        /// </summary>
        public Task<Dictionary<string, DeleteLinkedFileStatus>> SendFeedDeleteFileRequest(ServerFileHeader header,
            IEnumerable<OdinId> recipients, IOdinContext odinContext) =>
            EnqueueDeletesByGlobalTransitIdAsync(
                new GlobalTransitIdFileIdentifier
                {
                    GlobalTransitId = header.FileMetadata.GlobalTransitId.GetValueOrDefault(),
                    TargetDrive = FeedApp.FeedDrive
                },
                new FileTransferOptions { FileSystemType = header.ServerMetadata.FileSystemType, TransferFileType = TransferFileType.Normal },
                recipients, odinContext, expectedVersionTag: null);

        private async Task<Dictionary<string, DeleteLinkedFileStatus>> EnqueueDeletesByGlobalTransitIdAsync(
            GlobalTransitIdFileIdentifier remoteGlobalTransitIdFileIdentifier,
            FileTransferOptions fileTransferOptions,
            IEnumerable<OdinId> recipients,
            IOdinContext odinContext,
            Guid? expectedVersionTag)
        {
            var fileId = new InternalDriveFileId()
            {
                FileId = remoteGlobalTransitIdFileIdentifier.GlobalTransitId,
                DriveId = SystemDriveConstants.TransientTempDrive.Alias
            };

            var sendResultTo = expectedVersionTag == null
                ? null
                : PeerSendResultTarget.Of(odinContext, remoteGlobalTransitIdFileIdentifier.TargetDrive.Alias,
                    remoteGlobalTransitIdFileIdentifier.GlobalTransitId, expectedVersionTag);

            return await EnqueueDeletes(fileId, remoteGlobalTransitIdFileIdentifier, fileTransferOptions, recipients,
                async r => (await ResolveClientAccessTokenAsync(r, odinContext)).ToAuthenticationToken().ToPortableBytes(),
                expectedVersionTag, sendResultTo);
        }

        public async Task<Dictionary<string, DeleteLinkedFileStatus>> SendDeleteFileRequest(
            InternalDriveFileId fileId,
            FileTransferOptions fileTransferOptions,
            IEnumerable<string> recipients,
            IOdinContext odinContext)
        {
            var recipientList = recipients?.ToList() ?? [];
            logger.LogDebug("[DeleteFlow] SendDeleteFileRequest -> tenant:{tenant} fileId:{fileId} fileSystemType:{fst} recipientCount:{rc}",
                odinContext.Tenant, fileId, fileTransferOptions.FileSystemType, recipientList.Count);

            var fs = _fileSystemResolver.ResolveFileSystem(fileTransferOptions.FileSystemType);
            var header = await fs.Storage.GetServerFileHeader(fileId, odinContext, confirmAMiss: true);

            if (null == header)
            {
                logger.LogWarning("[DeleteFlow] SendDeleteFileRequest -> file not found fileId:{fileId} fileSystemType:{fst}",
                    fileId, fileTransferOptions.FileSystemType);
                throw new OdinClientException("File not found", OdinClientErrorCode.InvalidFile);
            }

            if (recipientList.Count > 0)
            {
                AssertCanTellRecipientsToDelete(fileTransferOptions.FileSystemType, odinContext);
            }

            return await EnqueueDeletes(header, fileTransferOptions, recipientList.ToOdinIdList(),
                async r => (await ResolveClientAccessTokenAsync(r, odinContext)).ToAuthenticationToken().ToPortableBytes(),
                odinContext);
        }

        /// <summary>
        /// What telling recipients to delete a file needs: UseTransitWrite, as any file delete on a peer
        /// does, except in the comment file system, which keeps its long-standing rule (either transit key). Batches
        /// call it before their first file, so a refusal touches nothing.
        /// </summary>
        public static void AssertCanTellRecipientsToDelete(FileSystemType fileSystemType, IOdinContext odinContext)
        {
            if (fileSystemType == FileSystemType.Comment)
            {
                odinContext.PermissionsContext.AssertHasAtLeastOnePermission(PermissionKeys.UseTransitWrite,
                    PermissionKeys.UseTransitRead);
            }
            else
            {
                odinContext.PermissionsContext.AssertCanUsePeer(PeerAccess.Write);
            }
        }

        /// <summary>
        /// Each distinct recipient's encrypted access token, null for one the caller is no longer connected to. Resolved
        /// once for a whole batch, so a refusal (no transit permission, no ICR key) comes before anything is sent.
        /// </summary>
        public async Task<Dictionary<OdinId, byte[]>> ResolveRecipientTokensAsync(IEnumerable<OdinId> recipients,
            FileSystemType fileSystemType, IOdinContext odinContext)
        {
            var tokens = new Dictionary<OdinId, byte[]>();
            var distinct = recipients.Distinct().ToList();
            if (distinct.Count > 0)
            {
                AssertCanTellRecipientsToDelete(fileSystemType, odinContext);
            }

            foreach (var recipient in distinct)
            {
                var token = await ResolveClientAccessTokenAsync(recipient, odinContext, failIfNotConnected: false);
                tokens[recipient] = token?.ToAuthenticationToken().ToPortableBytes();
            }

            return tokens;
        }

        /// <summary>
        /// Tells <paramref name="recipients"/> to delete their copies of the file <paramref name="header"/> describes, which
        /// the caller has already read, with the tokens <see cref="ResolveRecipientTokensAsync"/> resolved. A recipient
        /// without a token (no longer connected, or not resolved) is EnqueueFailed, and so is every recipient of a file
        /// never sent to anyone (no global transit id for them to match).
        /// </summary>
        public async Task<Dictionary<string, DeleteLinkedFileStatus>> SendDeleteFileRequest(ServerFileHeader header,
            IEnumerable<OdinId> recipients, IReadOnlyDictionary<OdinId, byte[]> recipientTokens, IOdinContext odinContext)
        {
            var list = recipients?.ToList() ?? [];
            if (header.FileMetadata.GlobalTransitId == null)
            {
                return list.ToDictionary(r => r.DomainName, _ => DeleteLinkedFileStatus.EnqueueFailed);
            }

            var options = new FileTransferOptions
            {
                FileSystemType = header.ServerMetadata.FileSystemType,
                TransferFileType = TransferFileType.Normal
            };
            return await EnqueueDeletes(header, options, list,
                r => Task.FromResult(recipientTokens.GetValueOrDefault(r)), odinContext);
        }

        private async Task<Dictionary<string, DeleteLinkedFileStatus>> EnqueueDeletes(ServerFileHeader header,
            FileTransferOptions fileTransferOptions, IEnumerable<OdinId> recipients, Func<OdinId, Task<byte[]>> tokenFor,
            IOdinContext odinContext)
        {
            var fileId = header.FileMetadata.File;
            var remoteGlobalTransitIdFileIdentifier = new GlobalTransitIdFileIdentifier()
            {
                GlobalTransitId = header.FileMetadata.GlobalTransitId.GetValueOrDefault(),
                TargetDrive = odinContext.PermissionsContext.GetTargetDrive(fileId.DriveId)
            };

            logger.LogDebug("[DeleteFlow] SendDeleteFileRequest -> fileId: {fileId} -> resolved gtid:{gtid} targetDrive:{drive}; calling EnqueueDeletes",
                fileId,
                remoteGlobalTransitIdFileIdentifier.GlobalTransitId,
                remoteGlobalTransitIdFileIdentifier.TargetDrive);

            return await EnqueueDeletes(fileId, remoteGlobalTransitIdFileIdentifier, fileTransferOptions, recipients, tokenFor);
        }

        /// <summary>
        /// Sends a notification to the original sender indicating the file was read for all files created before asOfTimestamp
        /// </summary>
        public async Task<SendReadReceiptResult> SendReadReceipt(Guid driveId, FileQueryParams queryParams, UnixTimeUtc upToTimestamp,
            IOdinContext odinContext,
            FileSystemType fileSystemType, UnixTimeUtc? timestamp = null)
        {
            var fs = _fileSystemResolver.ResolveFileSystem(fileSystemType);

            var qp = new FileQueryParams
            {
                FileType = queryParams?.FileType,
                DataType = queryParams?.DataType,
                ArchivalStatus = queryParams?.ArchivalStatus,
                Sender = queryParams?.Sender,
                GroupId = queryParams?.GroupId,
                UserDate = queryParams?.UserDate,
                ClientUniqueIdAtLeastOne = queryParams?.ClientUniqueIdAtLeastOne,
                TagsMatchAtLeastOne = queryParams?.TagsMatchAtLeastOne,
                TagsMatchAll = queryParams?.TagsMatchAll,
                LocalTagsMatchAtLeastOne = queryParams?.LocalTagsMatchAtLeastOne,
                LocalTagsMatchAll = queryParams?.LocalTagsMatchAll,
                GlobalTransitId = queryParams?.GlobalTransitId,


                FileState = [FileState.Active]
            };

            var options = new QueryBatchResultOptions
            {
                MaxRecords = 1000,
                IncludeHeaderContent = false,
                ExcludePreviewThumbnail = true,
                ExcludeServerMetaData = true,
                IncludeTransferHistory = false,
                Cursor = new QueryBatchCursor(upToTimestamp), // files up to this point
                Ordering = QueryBatchSortOrder.OldestFirst,
                Sorting = QueryBatchSortField.CreatedDate
            };

            var results = await fs.Query.GetBatch(driveId, qp, options, odinContext);

            var files = results.SearchResults
                .Where(f => f.FileMetadata.LocalAppData?.ReadTime == null // not already set
                            && !f.IsOriginalAuthor(odinContext.Caller.OdinId.GetValueOrDefault()))
                .Select(f => new InternalDriveFileId(driveId, f.FileId))
                .ToList();

            return await SendReadReceipt(files, odinContext, fileSystemType, timestamp);
        }

        /// <summary>
        /// Sends a notification to the original sender indicating the file was read
        /// </summary>
        public async Task<SendReadReceiptResult> SendReadReceipt(List<InternalDriveFileId> files, IOdinContext odinContext,
            FileSystemType fileSystemType, UnixTimeUtc? timestamp = null)
        {
            var fs = _fileSystemResolver.ResolveFileSystem(fileSystemType);
            foreach (var file in files)
            {
                await fs.Storage.AssertCanReadOrWriteToDriveAsync(file.DriveId, odinContext);
            }

            // This is all ugly mapping code but 🤷
            var intermediateResults = new List<(ExternalFileIdentifier File, SendReadReceiptResultRecipientStatusItem StatusItem)>();
            foreach (var fileId in files)
            {
                var externalFile = new ExternalFileIdentifier()
                {
                    FileId = fileId.FileId,
                    TargetDrive = odinContext.PermissionsContext.GetTargetDrive(fileId.DriveId)
                };

                var statusItem = await EnqueueReadReceiptAsync(fileId, odinContext, fileSystemType);
                intermediateResults.Add((externalFile, statusItem));
            }

            await backgroundServiceNotifier.NotifyWorkAvailableAsync();

            // This, too, is all ugly mapping code but 🤷
            var results = new List<SendReadReceiptResultFileItem>();
            foreach (var item in intermediateResults.GroupBy(i => i.File))
            {
                results.Add(new SendReadReceiptResultFileItem
                {
                    File = item.Key,
                    Status = item.Select(i => i.StatusItem).ToList()
                });
            }

            var successfulFiles = new List<InternalDriveFileId>();
            foreach (var file in files)
            {
                // Update localappdata for this file now that we've enqueued everything
                try
                {
                    var success = await fs.Storage.UpdateLocalReadTime(file, odinContext, timestamp);
                    if (success)
                    {
                        successfulFiles.Add(file);
                    }
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Failed to update local read time for file: {file}", file);
                }
            }

            return new SendReadReceiptResult()
            {
                Results = results
            };
        }


        /// <summary>
        /// Tells a peer identity to send a push notification to its owner
        /// </summary>
        public async Task SendPeerPushNotification(AppNotificationOptions options, Guid driveId, IOdinContext odinContext)
        {
            OdinValidationUtils.AssertValidRecipientList(options.Recipients, false);
            AssertRecipientCount(options.Recipients.Count);

            //ISSUE: this is running as the identity uploading the file, which cannot read the ICR key to decrypt the CAT
            // var clientAuthToken = await ResolveClientAccessTokenAsync(recipient, odinContext, false);
            // if (null == clientAuthToken)
            // {
            //     logger.LogDebug("Attempt to distribute to recipient ({r}) who is not connected", recipient);
            //     return;
            // }

            foreach (var recipient in options.Recipients.Without(odinContext.Tenant))
            {
                try
                {
                    var item = new OutboxFileItem
                    {
                        Recipient = recipient,
                        Priority = 100, //super high priority to ensure these are sent quickly,
                        Type = OutboxItemType.PeerPushNotification,
                        AttemptCount = 0,
                        File = new InternalDriveFileId()
                        {
                            DriveId = driveId,
                            FileId = SequentialGuid.CreateGuid()
                        },
                        DependencyFileId = default,
                        State = new OutboxItemState
                        {
                            TransferInstructionSet = null,
                            OriginalTransitOptions = null,
                            // EncryptedClientAuthToken = clientAuthToken.ToAuthenticationToken().ToPortableBytes(),
                            Data = OdinSystemSerializer.Serialize(new PushNotificationOutboxRecord()
                                {
                                    SenderId = odinContext.GetCallerOdinIdOrFail(),
                                    Options = options,
                                    Timestamp = UnixTimeUtc.Now()
                                        .milliseconds
                                })
                                .ToUtf8ByteArray()
                        },
                    };

                    await peerOutbox.AddItemAsync(item, useUpsert: true);
                }
                catch (Exception e)
                {
                    logger.LogInformation(e, "Failed why enqueueing peer push notification for recipient ({r})", recipient);
                }
            }

            if (options.Recipients.Any(r => r == odinContext.Tenant))
            {
                var senderId = odinContext.GetCallerOdinIdOrFail();
                var newContext = OdinContextUpgrades.UpgradeToPeerTransferContext(odinContext);
                await pushNotificationService.EnqueueNotification(senderId, options, newContext);
            }
        }

        // 

        private async Task<SendReadReceiptResultRecipientStatusItem> EnqueueReadReceiptAsync(InternalDriveFileId fileId,
            IOdinContext odinContext,
            FileSystemType fileSystemType)
        {
            var fs = _fileSystemResolver.ResolveFileSystem(fileSystemType);
            var header = await fs.Storage.GetServerFileHeader(fileId, odinContext, confirmAMiss: true);

            if (header == null)
            {
                return new SendReadReceiptResultRecipientStatusItem()
                {
                    Recipient = null,
                    Status = SendReadReceiptResultStatus.FileDoesNotExist
                };
            }

            if (string.IsNullOrEmpty(header.FileMetadata.SenderOdinId?.Trim()))
            {
                return new SendReadReceiptResultRecipientStatusItem()
                {
                    Recipient = null,
                    Status = SendReadReceiptResultStatus.FileDoesNotHaveSender
                };
            }

            var recipient = (OdinId)header.FileMetadata.SenderOdinId;

            if (recipient == odinContext.Tenant)
            {
                return new SendReadReceiptResultRecipientStatusItem()
                {
                    Recipient = null,
                    Status = SendReadReceiptResultStatus.CannotSendReadReceiptToSelf
                };
            }


            if (header.FileMetadata.GlobalTransitId == null)
            {
                return new SendReadReceiptResultRecipientStatusItem()
                {
                    Recipient = recipient,
                    Status = SendReadReceiptResultStatus.MissingGlobalTransitId
                };
            }

            var clientAuthToken = await ResolveClientAccessTokenAsync(recipient, odinContext, false);
            if (null == clientAuthToken)
            {
                return new SendReadReceiptResultRecipientStatusItem()
                {
                    Recipient = recipient,
                    Status = SendReadReceiptResultStatus.NotConnectedToOriginalSender
                };
            }

            var request = new MarkFileAsReadRequest()
            {
                GlobalTransitIdFileIdentifier = new GlobalTransitIdFileIdentifier
                {
                    TargetDrive = odinContext.PermissionsContext.GetTargetDrive(fileId.DriveId),
                    GlobalTransitId = header.FileMetadata.GlobalTransitId.GetValueOrDefault()
                },
                FileSystemType = fileSystemType
            };

            var outboxItem = new OutboxFileItem
            {
                Recipient = recipient,
                File = header.FileMetadata.File,
                Priority = 100,
                Type = OutboxItemType.ReadReceipt,
                State = new OutboxItemState
                {
                    Recipient = null,
                    IsTransientFile = false,
                    TransferInstructionSet = null,
                    OriginalTransitOptions = null,
                    EncryptedClientAuthToken = clientAuthToken.ToPortableBytes(),
                    Data = OdinSystemSerializer.Serialize(request).ToUtf8ByteArray()
                }
            };

            await peerOutbox.AddItemAsync(outboxItem, useUpsert: true);

            logger.LogDebug("Enqueued Read-receipt for GTID: {g}", header.FileMetadata.GlobalTransitId);
            return new SendReadReceiptResultRecipientStatusItem()
            {
                Recipient = recipient,
                Status = SendReadReceiptResultStatus.Enqueued
            };
        }

        private async Task<Dictionary<string, DeleteLinkedFileStatus>> EnqueueDeletes(InternalDriveFileId fileId,
            GlobalTransitIdFileIdentifier remoteGlobalTransitIdFileIdentifier,
            FileTransferOptions fileTransferOptions,
            IEnumerable<OdinId> recipients,
            Func<OdinId, Task<byte[]>> tokenFor,
            Guid? expectedVersionTag = null,
            PeerSendResultTarget sendResultTo = null)
        {
            var results = new Dictionary<string, DeleteLinkedFileStatus>();

            foreach (var recipient in recipients)
            {
                var encryptedClientAccessToken = await tokenFor(recipient);
                if (encryptedClientAccessToken == null)
                {
                    results.Add(recipient.DomainName, DeleteLinkedFileStatus.EnqueueFailed);
                    continue;
                }

                var item = new OutboxFileItem()
                {
                    Recipient = recipient,
                    Priority = 100,
                    Type = OutboxItemType.DeleteRemoteFile,
                    File = fileId,
                    DependencyFileId = default,
                    State = new OutboxItemState
                    {
                        Recipient = null,
                        IsTransientFile = false,
                        TransferInstructionSet = null,
                        OriginalTransitOptions = null,
                        EncryptedClientAuthToken = encryptedClientAccessToken,
                        Data = OdinSystemSerializer.Serialize(new DeleteRemoteFileRequest()
                        {
                            RemoteGlobalTransitIdFileIdentifier = remoteGlobalTransitIdFileIdentifier,
                            FileSystemType = fileTransferOptions.FileSystemType,
                            ExpectedVersionTag = expectedVersionTag
                        }).ToUtf8ByteArray(),
                        SendResultTo = sendResultTo
                    }
                };

                await peerOutbox.AddItemAsync(item, useUpsert: true);
                results.Add(recipient.DomainName, DeleteLinkedFileStatus.Enqueued);

                logger.LogDebug("[DeleteFlow] EnqueueDeletes -> outbox item added recipient:{recipient} gtid:{gtid} fileId:{fileId} fileSystemType:{fst}",
                    recipient, remoteGlobalTransitIdFileIdentifier.GlobalTransitId, fileId, fileTransferOptions.FileSystemType);
            }

            logger.LogDebug("[DeleteFlow] EnqueueDeletes -> notifying outbox processor of {count} new delete item(s) for gtid:{gtid}",
                results.Count, remoteGlobalTransitIdFileIdentifier.GlobalTransitId);

            await backgroundServiceNotifier.NotifyWorkAvailableAsync();

            return results;
        }

        private EncryptedRecipientTransferInstructionSet CreateTransferInstructionSet(KeyHeader keyHeaderToBeEncrypted,
            ClientAccessToken clientAccessToken,
            TargetDrive targetDrive,
            TransferFileType transferFileType,
            FileSystemType fileSystemType, TransitOptions transitOptions)
        {
            var sharedSecret = clientAccessToken.SharedSecret;
            var iv = ByteArrayUtil.GetRndByteArray(16);
            var sharedSecretEncryptedKeyHeader = EncryptedKeyHeader.EncryptKeyHeaderAes(keyHeaderToBeEncrypted, iv, ref sharedSecret);

            return new EncryptedRecipientTransferInstructionSet()
            {
                TargetDrive = targetDrive,
                TransferFileType = transferFileType,
                FileSystemType = fileSystemType,
                SharedSecretEncryptedKeyHeader = sharedSecretEncryptedKeyHeader,
            };
        }

        /// <summary>
        /// The key header <paramref name="recipient"/> is sent: the one the sender's client sealed for them, passed on as it
        /// came; or, with none for them, the file's own, sealed by this server to their drive's write-only key
        /// (<paramref name="sealTo"/>, <see cref="ServerSealedDrive"/>), and otherwise as it is, to lock with their shared
        /// secret.  With no key header of the file's own here (<paramref name="own"/> is null: a zero-knowledge drive's),
        /// only the first (<see cref="ZkDriveFiles.AssertMayBeSent"/>).
        /// </summary>
        /// <remarks>
        /// A recipient's keys file lists every drive this identity may write to.  A file to any of them is sealed, and
        /// their server writes it at once whether or not this identity may read the drive; all but a community channel
        /// (<see cref="PeerPublicKey.IsCommunityChannel"/>), which takes no sealed file.  A drive the file doesn't list was
        /// granted since it was fetched, or the file is from before drives were listed by id: their keys are fetched again
        /// first.  With no keys to be had (no file or not this drive in it, and they don't answer) the send to them fails
        /// rather than go unsealed (<see cref="RecipientKeysUnavailableException"/>).
        /// </remarks>
        private async Task<KeyHeader> KeyHeaderForAsync(OdinId recipient, IReadOnlyDictionary<string, EncryptedKeyHeader> sealedFor,
            KeyHeader own, Guid? sealTo, IOdinContext odinContext)
        {
            if (sealedFor != null && sealedFor.TryGetValue(recipient.DomainName, out var theirs))
            {
                return new ClientLockedKeyHeader(theirs);
            }

            if (own == null)
            {
                // An ordinary outcome, once for each such recipient of each send: not worth a line at Information
                throw new RecipientKeysUnavailableException(recipient,
                    "the sender's client sealed no key header for them, and a zero-knowledge drive's server seals none", LogLevel.Debug);
            }

            if (sealTo is not { } driveId)
            {
                return own;
            }

            var keys = await contactKeysService.GetConnectedAsync(recipient, odinContext,
                           usable: stored => StoredKey.DriveKey(stored, driveId) != null, sendingToDrive: driveId)
                       ?? throw new RecipientKeysUnavailableException(recipient, "none of their public keys could be had",
                           LogLevel.Information);
            // Not listed even now: they don't let this identity write there, and will say so
            if (StoredKey.DriveKey(keys, driveId) is not { IsCommunityChannel: not true } key || !key.IsWellFormed())
            {
                return own;
            }

            return new ClientLockedKeyHeader(EncryptedKeyHeader.SealedTo(own, key.PublicKeyJwk()));
        }

        /// <summary>The file's key couldn't be sealed for <paramref name="recipient"/> (<see cref="ZkDriveFiles.AssertMayBeSent"/>)</summary>
        private sealed class RecipientKeysUnavailableException(OdinId recipient, string why, LogLevel logAt)
            : OdinClientException($"The file's key couldn't be sealed for {recipient}: {why}",
                OdinClientErrorCode.RemoteServerOfflineOrUnavailable)
        {
            /// <summary>The level its "Not queued" line is logged at</summary>
            public LogLevel LogAt { get; } = logAt;
        }

        /// <summary>
        /// Says on <paramref name="file"/>'s transfer history that it wasn't queued for <paramref name="recipient"/>
        /// (<see cref="LatestTransferStatus.RecipientKeysUnavailable"/>): a failed send the sender's client sees on the file,
        /// and makes again later (<see cref="SendStoredFileAsync"/>).
        /// </summary>
        private async Task MarkKeysUnavailableAsync(IDriveFileSystem fs, InternalDriveFileId file, OdinId recipient,
            IOdinContext odinContext)
        {
            // Best effort: the upload's answer says it too, and a failure here must not lose the other recipients' sends
            try
            {
                await fs.Storage.InitiateTransferHistoryAsync(file, recipient, odinContext);
                var recorded = await fs.Storage.UpdateTransferHistory(file, recipient,
                    new UpdateTransferHistoryData { LatestTransferStatus = LatestTransferStatus.RecipientKeysUnavailable, IsInOutbox = false },
                    odinContext, markComplete: null);
                if (!recorded)
                {
                    // The history was just set to "in the outbox" for them, and stays so
                    logger.LogError("Could not record on file {file} that its key couldn't be sealed for {recipient}: the " +
                                    "transfer history was not updated", file, recipient);
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Could not record on file {file} that its key couldn't be sealed for {recipient}", file, recipient);
            }
        }

        /// <summary>
        /// The id a recipient's keys file names <paramref name="targetDrive"/> by, when this server seals the file's key for
        /// each recipient (<see cref="KeyHeaderForAsync"/>): for an encrypted standard file whose key it holds
        /// (<paramref name="own"/>), sent as a file.  Null otherwise: a deposit goes on as it is, a zero-knowledge drive's
        /// file has no key header here to seal (<paramref name="own"/> is null), and a comment is never sealed.
        /// </summary>
        private static Guid? ServerSealedDrive(TargetDrive targetDrive, bool isEncrypted, KeyHeader own,
            TransferFileType transferFileType, FileSystemType fileSystemType)
        {
            var seals = isEncrypted && own is not (null or ClientLockedKeyHeader) &&
                        transferFileType == TransferFileType.Normal && fileSystemType == FileSystemType.Standard &&
                        !UnsealedDrivesForTests.ContainsKey(targetDrive.Alias);
            return seals ? targetDrive.Alias : null;
        }

        /// <summary>
        /// Test seam: a file sent to one of these drives isn't sealed by this server, as servers sent files before they
        /// sealed them.  It waits in the recipient's inbox, which must still process what it holds from then.
        /// </summary>
        internal static readonly ConcurrentDictionary<Guid, bool> UnsealedDrivesForTests = new();

        private async Task<(Dictionary<string, TransferStatus> transferStatus, IEnumerable<OutboxFileItem>)> CreateOutboxItems(
            InternalDriveFileId internalFile,
            TransitOptions options,
            FileTransferOptions fileTransferOptions,
            IOdinContext odinContext,
            int priority,
            DataSource overrideDataSource,
            bool tellSendersClient)
        {
            var fs = _fileSystemResolver.ResolveFileSystem(fileTransferOptions.FileSystemType);
            var drive = await driveManager.GetDriveAsync(internalFile.DriveId, failIfInvalid: true);
            TargetDrive targetDrive = options.RemoteTargetDrive ?? drive.TargetDriveInfo;

            var status = new Dictionary<string, TransferStatus>();
            var outboxItems = new List<OutboxFileItem>();

            if (options.Recipients?.Contains(tenantContext.HostOdinId) ?? false)
            {
                throw new OdinClientException("Cannot transfer a file to the sender; what's the point?",
                    OdinClientErrorCode.InvalidRecipient);
            }

            var header = await fs.Storage.GetServerFileHeader(internalFile, odinContext, confirmAMiss: true)
                         ?? throw new OdinClientException($"No such file {internalFile.FileId}", OdinClientErrorCode.FileNotFound);
            var sealedFor = options.RecipientKeyHeaders;
            var recipients = options.Recipients!.ToOdinIdList();
            ZkDriveFiles.AssertMayBeSent(drive, fileTransferOptions.FileSystemType, header.FileMetadata.IsEncrypted,
                header.EncryptedKeyHeader?.Iv, recipients, sealedFor, options.IsTransient, odinContext);
            // Sending needs the drive key, except for a deposit: its key header goes on sealed, as it was
            // written, and the recipient's browser opens it.  A zero-knowledge drive has none: its file goes with sealedFor,
            // to those who have one there (KeyHeaderForAsync)
            var keyHeader = drive.IsZeroKnowledge ? null : Deposits.OpenWithDriveKey(header, odinContext);
            var sealTo = ServerSealedDrive(targetDrive, header.FileMetadata.IsEncrypted, keyHeader,
                fileTransferOptions.TransferFileType, fileTransferOptions.FileSystemType);
            var keptOptions = options.ForOutboxItem();

            foreach (var recipient in recipients)
            {
                try
                {
                    //TODO: i need to resolve the token outside of transit, pass it in as options instead
                    //TODO: apply encryption before storing in the outbox
                    var clientAuthToken = await ResolveClientAccessTokenAsync(recipient, odinContext, PeerAccess.Write);
                    var encryptedClientAccessToken = clientAuthToken.ToAuthenticationToken().ToPortableBytes();

                    outboxItems.Add(new OutboxFileItem()
                    {
                        Priority = priority,
                        Type = OutboxItemType.File,
                        File = internalFile,
                        Recipient = recipient,
                        DependencyFileId = options.OutboxDependencyFileId,
                        State = new OutboxItemState()
                        {
                            IsTransientFile = options.IsTransient,
                            Attempts = { },
                            OriginalTransitOptions = keptOptions,
                            EncryptedClientAuthToken = encryptedClientAccessToken,
                            TransferInstructionSet = CreateTransferInstructionSet(
                                await KeyHeaderForAsync(recipient, sealedFor, keyHeader, sealTo, odinContext),
                                clientAuthToken,
                                targetDrive,
                                fileTransferOptions.TransferFileType,
                                fileTransferOptions.FileSystemType,
                                options),
                            Data = [],
                            DataSourceOverride = overrideDataSource,
                            SendResultTo = tellSendersClient
                                ? PeerSendResultTarget.Of(odinContext, targetDrive.Alias,
                                    options.OverrideRemoteGlobalTransitId ?? header.FileMetadata.GlobalTransitId,
                                    header.FileMetadata.VersionTag)
                                : null
                        }
                    });

                    status.Add(recipient, TransferStatus.Enqueued);
                }
                catch (RecipientKeysUnavailableException ex)
                {
                    logger.Log(ex.LogAt, "Not queued: {msg}", ex.Message);
                    await MarkKeysUnavailableAsync(fs, internalFile, recipient, odinContext);
                    status.Add(recipient, TransferStatus.EnqueuedFailed);
                }
                catch (Exception ex)
                {
                    logger.LogError("Failed while creating outbox item {msg}", ex.Message);
                    status.Add(recipient, TransferStatus.EnqueuedFailed);
                }
            }

            return (status, outboxItems);
        }

        private async Task<(Dictionary<string, TransferStatus> transferStatus, IEnumerable<OutboxFileItem> outboxItems)>
            CreateUpdateOutboxItemsAsync(InternalDriveFileId sourceFile,
                KeyHeader keyHeader,
                UpdateRemoteFileRequest request,
                List<OdinId> recipients,
                int priority,
                FileSystemType fileSystemType,
                UpdateLocale updateLocale,
                IOdinContext odinContext, DataSource overrideDataSource,
                IReadOnlyDictionary<string, EncryptedKeyHeader> sealedFor,
                bool isEncrypted)
        {
            var status = new Dictionary<string, TransferStatus>();
            var outboxItems = new List<OutboxFileItem>();
            // A zero-knowledge drive's update comes with its own key header locked with the drive's key, which goes to no one:
            // none of the file's here, as for its new file (CreateOutboxItems)
            var own = (await driveManager.GetDriveAsync(sourceFile.DriveId, failIfInvalid: true)).IsZeroKnowledge ? null : keyHeader;
            var sealTo = ServerSealedDrive(request.File.TargetDrive, isEncrypted, own, TransferFileType.Normal, fileSystemType);

            foreach (var recipient in recipients)
            {
                try
                {
                    var clientAuthToken = await ResolveClientAccessTokenAsync(recipient, odinContext, PeerAccess.Write);
                    var encryptedClientAccessToken = clientAuthToken.ToAuthenticationToken().ToPortableBytes();

                    var iv = ByteArrayUtil.GetRndByteArray(16);
                    var ss = clientAuthToken.SharedSecret;

                    var updateInstructionSet = new EncryptedRecipientFileUpdateInstructionSet()
                    {
                        FileSystemType = fileSystemType,
                        EncryptedKeyHeader = EncryptedKeyHeader.EncryptKeyHeaderAes(
                            await KeyHeaderForAsync(recipient, sealedFor, own, sealTo, odinContext), iv, ref ss),
                        Request = request
                    };


                    outboxItems.Add(new OutboxFileItem()
                    {
                        Type = OutboxItemType.RemoteFileUpdate,
                        File = sourceFile,
                        Priority = priority,
                        Recipient = recipient,
                        State = new OutboxItemState
                        {
                            Recipient = null,
                            IsTransientFile = updateLocale == UpdateLocale.Peer,
                            EncryptedClientAuthToken = encryptedClientAccessToken,
                            TransferInstructionSet = new EncryptedRecipientTransferInstructionSet()
                            {
                                FileSystemType = fileSystemType
                            },
                            OriginalTransitOptions = null,
                            DataSourceOverride = overrideDataSource,
                            Data = OdinSystemSerializer.Serialize(updateInstructionSet).ToUtf8ByteArray(),
                            SendResultTo = updateLocale == UpdateLocale.Peer
                                ? PeerSendResultTarget.Of(odinContext, request.File.TargetDrive.Alias, request.File.GlobalTransitId,
                                    request.NewVersionTag)
                                : null
                        }
                    });

                    status.Add(recipient, TransferStatus.Enqueued);
                }
                catch (RecipientKeysUnavailableException ex)
                {
                    logger.Log(ex.LogAt, "Not queued: {msg}", ex.Message);
                    // An update of a file on the recipient's drive alone has no file here to say it on
                    if (updateLocale != UpdateLocale.Peer)
                    {
                        await MarkKeysUnavailableAsync(_fileSystemResolver.ResolveFileSystem(fileSystemType), sourceFile, recipient,
                            odinContext);
                    }

                    status.Add(recipient, TransferStatus.EnqueuedFailed);
                }
                catch (Exception ex)
                {
                    logger.LogInformation("Failed while creating outbox item {msg}", ex.Message);
                    status.Add(recipient, TransferStatus.EnqueuedFailed);
                }
            }

            return (status, outboxItems);
        }
    }
}