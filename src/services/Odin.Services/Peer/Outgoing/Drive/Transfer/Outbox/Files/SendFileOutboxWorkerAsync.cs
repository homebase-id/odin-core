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
using Refit;
using Odin.Services.Peer.Outgoing.Drive.Query;

namespace Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox.Files;

public class SendFileOutboxWorkerAsync(
    OutboxFileItem fileItem,
    FileSystemResolver fileSystemResolver,
    ILogger<SendFileOutboxWorkerAsync> logger,
    OdinConfiguration odinConfiguration,
    IOdinHttpClientFactory odinHttpClientFactory,
    PeerDriveQueryService peerDriveQueryService,
    ContactKeysService contactKeysService,
    IMediator mediator
) : OutboxWorkerBase(fileItem, logger, fileSystemResolver, odinConfiguration, mediator)
{
    public async Task<OutboxProcessingResult> Send(IOdinContext odinContext, CancellationToken cancellationToken)
    {
        try
        {
            AssertHasRemainingAttempts();

            logger.LogDebug("Start: Sending file: {file} to {recipient}", FileItem.File, FileItem.Recipient);

            Guid versionTag = default;
            Guid globalTransitId = default;
            Guid? recipientsVersionTag = null;

            await PerformanceCounter.MeasureExecutionTime("Outbox SendOutboxFileItemAsync", async () =>
            {
                (versionTag, globalTransitId, recipientsVersionTag) = await SendOutboxFileItemAsync(FileItem, odinContext, cancellationToken);
            });

            await UpdateFileTransferHistory(globalTransitId, versionTag, odinContext);
            await TellSendersClientAsync(LatestTransferStatus.Delivered, willRetry: false, recipientsVersionTag);
            logger.LogDebug("Successful transfer of {gtid} to {recipient} - ", globalTransitId, FileItem.Recipient);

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

    /// <returns>The sent file's version tag and global transit id, and the version tag the recipient's server says its copy
    /// has</returns>
    private async Task<(Guid versionTag, Guid globalTransitId, Guid? recipientsVersionTag)> SendOutboxFileItemAsync(
        OutboxFileItem outboxFileItem,
        IOdinContext odinContext,
        CancellationToken cancellationToken)
    {
        OdinId recipient = outboxFileItem.Recipient;
        var file = outboxFileItem.File;
        var options = outboxFileItem.State.OriginalTransitOptions;

        var instructionSet = FileItem.State.TransferInstructionSet;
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

        if (options.UseAppNotification)
        {
            instructionSet.AppNotificationOptions = options.AppNotificationOptions;
        }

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
                logger.LogDebug("SendHostToHost BEGIN recipient:{recipient}", recipient.ToString());

                transferKeyHeaderMemory = new MemoryStream(OdinSystemSerializer.Serialize(instructionSet).ToUtf8ByteArray());

                var transferKeyHeaderStreamPart = new StreamPart(
                    transferKeyHeaderMemory,
                    "transferInstructionSet.encrypted", "application/json",
                    Enum.GetName(MultipartHostTransferParts.TransferKeyHeader));
                
                (metaDataStream, var metaDataStreamPart, payloadStreams, var payloadStreamParts) = await PackageFileStreamsAsync(
                    header,
                    odinContext,
                    options.OverrideRemoteGlobalTransitId,
                    outboxFileItem.State.DataSourceOverride);

                var client = await odinHttpClientFactory.CreateClientUsingAccessTokenAsync<IPeerTransferHttpClient>(
                    recipient, clientAuthToken, timeout: PeerFileSendTimeout.For(header, Configuration.Host));

                var response = await client.SendHostToHost(
                    transferKeyHeaderStreamPart, metaDataStreamPart, payloadStreamParts.ToArray(), cancellationToken);

                logger.LogDebug("SendHostToHost END recipient:{recipient} status:{status}",
                    recipient.ToString(), response.StatusCode);

                return response;
            }
            catch (Exception e)
            {
                logger.LogDebug(e, "SendOutboxFileItemAsync:TrySendFile recipient:{recipient} (TryRetry) {message}",
                    recipient.ToString(), e.Message);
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
                return (versionTag, globalTransitId.GetValueOrDefault(), response.Content?.VersionTag);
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
        var update = new UpdateTransferHistoryData()
        {
            IsInOutbox = true,
            LatestTransferStatus = e.TransferStatus,
            VersionTag = null
        };

        var nextRunTime = CalculateNextRunTime(e.TransferStatus);

        logger.LogDebug(e, "Recoverable: Updating TransferHistory file {file} to status {status}.  Next Run Time {nrt} sec", e.File,
            e.TransferStatus,
            nextRunTime.AddMilliseconds(UnixTimeUtc.Now().milliseconds * -1).seconds);

        var fs = FileSystemResolver.ResolveFileSystem(FileItem.State.TransferInstructionSet.FileSystemType);
        await fs.Storage.UpdateTransferHistory(FileItem.File, FileItem.Recipient, update, odinContext, null);

        return nextRunTime;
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