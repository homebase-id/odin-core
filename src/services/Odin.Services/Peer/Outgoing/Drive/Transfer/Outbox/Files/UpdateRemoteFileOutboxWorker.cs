using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Time;
using Odin.Core.Util;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Contacts;
using Odin.Services.Configuration;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Peer.Incoming.Drive.Transfer.FileUpdate;
using Refit;
using Odin.Services.Peer.Outgoing.Drive.Query;

namespace Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox.Files;

public class UpdateRemoteFileOutboxWorker(
    OutboxFileItem fileItem,
    FileSystemResolver fileSystemResolver,
    ILogger<UpdateRemoteFileOutboxWorker> logger,
    OdinConfiguration odinConfiguration,
    IOdinHttpClientFactory odinHttpClientFactory,
    PeerDriveQueryService peerDriveQueryService,
    ContactKeysService contactKeysService,
    IMediator mediator) : OutboxWorkerBase(fileItem, logger, fileSystemResolver, odinConfiguration, mediator)
{
    public async Task<OutboxProcessingResult> Send(IOdinContext odinContext,
        CancellationToken cancellationToken)
    {
        try
        {
            AssertHasRemainingAttempts();
            logger.LogDebug("Start: Sending updated file: {file} to {recipient}", FileItem.File, FileItem.Recipient);

            Guid versionTag = default;
            Guid globalTransitId = default;
            Guid? recipientsVersionTag = null;

            await PerformanceCounter.MeasureExecutionTime("Outbox UpdateRemoteFileOutboxWorker", async () =>
            {
                (versionTag, globalTransitId, recipientsVersionTag) = await SendUpdatedFileItemAsync(FileItem, odinContext, cancellationToken);
            });

            logger.LogDebug("Success Sending updated file: {file} to {recipient} with gtid: {gtid}", FileItem.File, FileItem.Recipient,
                globalTransitId);

            if (!FileItem.State.IsTransientFile)
            {
                await UpdateFileTransferHistory(globalTransitId, versionTag, odinContext);
            }

            await TellSendersClientAsync(LatestTransferStatus.Delivered, willRetry: false, recipientsVersionTag);

            return OutboxProcessingResult.Complete();
        }
        catch (OdinOutboxProcessingException e)
        {
            try
            {
                return await HandleOutboxProcessingException(odinContext, e);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Error while handling the outbox processing exception " +
                                           "for file: {file} and recipient: {recipient} with version: " +
                                           "{version} and status: {status}",
                    e.File,
                    e.Recipient,
                    e.TransferStatus,
                    e.VersionTag);

                throw new OdinSystemException("Failed while handling Outbox Processing Exception", e);
            }
        }
    }

    /// <returns>The update's version tag and global transit id, and the version tag it gave the recipient's copy once
    /// written there (not yet from its inbox)</returns>
    private async Task<(Guid versionTag, Guid globalTransitId, Guid? recipientsVersionTag)> SendUpdatedFileItemAsync(
        OutboxFileItem outboxFileItem,
        IOdinContext odinContext,
        CancellationToken cancellationToken)
    {
        OdinId recipient = outboxFileItem.Recipient;
        var file = outboxFileItem.File;

        var instructionSet = outboxFileItem.State.DeserializeData<EncryptedRecipientFileUpdateInstructionSet>();
        var fileSystem = FileSystemResolver.ResolveFileSystem(instructionSet.FileSystemType);
        var header = await fileSystem.Storage.GetServerFileHeader(outboxFileItem.File, odinContext, confirmAMiss: true);
        var versionTag = header.FileMetadata.VersionTag.GetValueOrDefault();
        var globalTransitId = header.FileMetadata.GlobalTransitId;

        if (header.ServerMetadata.AllowDistribution == false)
        {
            throw new OdinOutboxProcessingException("File does not allow distribution")
            {
                TransferStatus = LatestTransferStatus.SourceFileDoesNotAllowDistribution,
                VersionTag = versionTag,
                Recipient = recipient,
                File = file
            };
        }

        // var theDrive = await driveManager.GetDrive(file.DriveId);
        var redactedAcl = header.ServerMetadata.AccessControlList;
        redactedAcl?.OdinIdList?.Clear();
        instructionSet.OriginalAcl = redactedAcl;

        var decryptedClientAuthTokenBytes = outboxFileItem.State.EncryptedClientAuthToken;
        var clientAuthToken = ClientAuthenticationToken.FromPortableBytes(decryptedClientAuthTokenBytes);
        decryptedClientAuthTokenBytes.Wipe(); //never send the client auth token; even if encrypted

        async Task<ApiResponse<PeerTransferResponse>> TrySendFile()
        {
            Stream transferKeyHeaderMemory = null;
            Stream metaDataStream = null;
            List<Stream> payloadStreams = [];

            try
            {
                logger.LogDebug("UpdatePeerFile BEGIN");

                transferKeyHeaderMemory = new MemoryStream(OdinSystemSerializer.Serialize(instructionSet).ToUtf8ByteArray());

                var transferKeyHeaderStreamPart = new StreamPart(
                    transferKeyHeaderMemory,
                    "transferInstructionSet.encrypted", "application/json",
                    Enum.GetName(MultipartHostTransferParts.TransferKeyHeader));

                (metaDataStream, var metaDataStreamPart, payloadStreams, var payloadStreamParts) = await PackageFileStreamsAsync(
                    header,
                    odinContext,
                    datasourceOverride: FileItem.State.DataSourceOverride);

                var client = await odinHttpClientFactory.CreateClientUsingAccessTokenAsync<IPeerTransferHttpClient>(
                    recipient, clientAuthToken, timeout: PeerFileSendTimeout.For(header, Configuration.Host));

                var response = await client.UpdatePeerFile(
                    transferKeyHeaderStreamPart, metaDataStreamPart, payloadStreamParts.ToArray(), cancellationToken);

                logger.LogDebug("UpdatePeerFile END");

                return response;
            }
            catch (Exception e)
            {
                logger.LogDebug(e, "SendUpdatedFileItemAsync:TrySendFile (TryRetry) {message}", e.Message);
                throw;
            }
            finally
            {
                transferKeyHeaderMemory?.Dispose();
                metaDataStream?.Dispose();
                foreach (var stream in payloadStreams)
                {
                    stream?.Dispose();
                }
            }
        }

        try
        {
            ApiResponse<PeerTransferResponse> response = null;

            await TryRetry.Create()
                .WithAttempts(Configuration.Host.PeerOperationMaxAttempts)
                .WithDelay(Configuration.Host.PeerOperationDelayMs)
                .WithCancellation(cancellationToken)
                .ExecuteAsync(async () => { response = await TrySendFile(); });

            await RenewOutOfDateDriveKeysAsync(response, peerDriveQueryService, contactKeysService, recipient, clientAuthToken,
                odinContext);
            if (response.IsSuccessStatusCode)
            {
                // The recipient's copy takes the update's new version tag
                return (versionTag, globalTransitId.GetValueOrDefault(),
                    response.Content?.Code == PeerResponseCode.AcceptedDirectWrite ? instructionSet.Request.NewVersionTag : null);
            }

            throw new OdinOutboxProcessingException("Failed while sending the request")
            {
                TransferStatus = MapPeerErrorResponseHttpStatus(response),
                RetryAfter = OutboxRetryLater.RetryAfterFrom(response),
                VersionTag = versionTag,
                GlobalTransitId = globalTransitId,
                Recipient = recipient,
                File = file
            };
        }
        catch (TryRetryException ex)
        {
            var e = ex.InnerException;
            logger.LogDebug(e, "Failed processing outbox item (type={t}) from outbox. Message {e}", FileItem.Type, e.Message);

            if (e is HttpRequestException httpRequestException)
            {
                logger.LogDebug("HttpRequestException Error {e} and status code: {status}", httpRequestException.HttpRequestError,
                    httpRequestException.StatusCode);
            }

            var status = (e is TaskCanceledException or HttpRequestException or OperationCanceledException)
                ? LatestTransferStatus.RecipientServerNotResponding
                : LatestTransferStatus.UnknownServerError;

            throw new OdinOutboxProcessingException("Failed sending to recipient")
            {
                TransferStatus = status,
                VersionTag = versionTag,
                Recipient = recipient,
                GlobalTransitId = globalTransitId,
                File = file
            };
        }
    }

    protected override async Task<UnixTimeUtc> HandleRecoverableTransferStatus(IOdinContext odinContext,
        OdinOutboxProcessingException e)
    {
        logger.LogDebug(e, "Recoverable: Updating TransferHistory file {file} to status {status}.", e.File, e.TransferStatus);

        // As SendFileOutboxWorkerAsync does: without it the recipient kept its last status, usually Delivered from the
        // first send, so the sender couldn't tell the edit was stuck (#2087)
        var update = new UpdateTransferHistoryData()
        {
            IsInOutbox = true,
            LatestTransferStatus = e.TransferStatus,
            VersionTag = null
        };

        var fs = FileSystemResolver.ResolveFileSystem(FileItem.State.TransferInstructionSet.FileSystemType);
        await fs.Storage.UpdateTransferHistory(FileItem.File, FileItem.Recipient, update, odinContext, null);

        return CalculateNextRunTime(e.TransferStatus);
    }

    protected override async Task HandleUnrecoverableTransferStatus(OdinOutboxProcessingException e,
        IOdinContext odinContext)
    {
        logger.LogDebug(e, "Unrecoverable: Updating TransferHistory file {file} to status {status}.", e.File, e.TransferStatus);

        var update = new UpdateTransferHistoryData()
        {
            IsInOutbox = false,
            LatestTransferStatus = e.TransferStatus,
            VersionTag = null
        };

        var fs = FileSystemResolver.ResolveFileSystem(FileItem.State.TransferInstructionSet.FileSystemType);
        await fs.Storage.UpdateTransferHistory(FileItem.File, FileItem.Recipient, update, odinContext, null);
    }
}