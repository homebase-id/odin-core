using System;
using System.Threading.Tasks;
using Odin.Hosting.Controllers.Base.Drive;
using Odin.Hosting.UnifiedV2;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Peer.Outgoing.Drive.Transfer;
using Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox;
using Refit;

namespace Odin.Hosting.Tests._V2.ApiClient;

public interface IDriveWriterHttpClientApiV2
{
    private const string FileIdEndpoint = UnifiedApiRouteConstants.ByFileId;

    [Patch(FileIdEndpoint + "/update-local-metadata-tags")]
    Task<ApiResponse<UpdateLocalMetadataResult>> UpdateLocalMetadataTags([AliasAs("driveId:guid")] Guid driveId,
        [AliasAs("fileId:guid")] Guid fileId, [Body] UpdateLocalMetadataTagsRequestV2 request);

    [Patch(FileIdEndpoint + "/update-local-metadata-content")]
    Task<ApiResponse<UpdateLocalMetadataResult>> UpdateLocalMetadataContent([AliasAs("driveId:guid")] Guid driveId,
        [AliasAs("fileId:guid")] Guid fileId, [Body] UpdateLocalMetadataContentRequestV2 request);

    [Post(FileIdEndpoint + "/delete")]
    Task<ApiResponse<DeleteFileResultV2>> SoftDeleteFile([AliasAs("driveId:guid")] Guid driveId,
        [AliasAs("fileId:guid")] Guid fileId, [Body] DeleteFileOptionsV2 options);

    [Post(FileIdEndpoint + "/send")]
    Task<ApiResponse<SendFileResultV2>> SendFile([AliasAs("driveId:guid")] Guid driveId,
        [AliasAs("fileId:guid")] Guid fileId, [Body] SendFileRequestV2 request);

    [Post(FileIdEndpoint + "/delete-payload")]
    Task<ApiResponse<DeletePayloadResult>> DeletePayload([AliasAs("driveId:guid")] Guid driveId,
        [AliasAs("fileId:guid")] Guid fileId, [Body] DeletePayloadRequestV2 request);

    [Multipart]
    [Post(UnifiedApiRouteConstants.FilesRoot)]
    Task<ApiResponse<CreateFileResult>> CreateNewFile([AliasAs("driveId:guid")] Guid driveId, StreamPart[] streamdata);

    [Post(UnifiedApiRouteConstants.FilesRoot + "/copy")]
    Task<ApiResponse<CreateFileResult>> CopyFile([AliasAs("driveId:guid")] Guid driveId, [Body] CopyFileRequestV2 request);

    [Multipart]
    [Patch(FileIdEndpoint)]
    Task<ApiResponse<UpdateFileResult>> UpdateFileByFileId(
        [AliasAs("driveId:guid")] Guid driveId, 
        [AliasAs("fileId:guid")] Guid fileId,
        StreamPart[] streamdata);

    [Multipart]
    [Patch(UnifiedApiRouteConstants.PeerByGtid)]
    Task<ApiResponse<UpdateFileResult>> UpdatePeerFileByGlobalTransitId(
        [AliasAs("odinId")] string odinId,
        [AliasAs("driveId:guid")] Guid driveId,
        [AliasAs("gtid:guid")] Guid globalTransitId,
        StreamPart[] streamdata);

    [Get(UnifiedApiRouteConstants.PeerSendStatus)]
    Task<ApiResponse<PeerSendStatus>> GetPeerSendStatus(
        [AliasAs("odinId")] string odinId,
        [AliasAs("driveId:guid")] Guid driveId,
        [AliasAs("gtid:guid")] Guid globalTransitId,
        [Query] Guid? sentVersionTag);

    [Multipart]
    [Patch(UnifiedApiRouteConstants.ByUniqueId)]
    Task<ApiResponse<UpdateFileResult>> UpdateFileByUniqueId(
        [AliasAs("driveId:guid")] Guid driveId,
        [AliasAs("uid:guid")] Guid uniqueId,
        StreamPart[] streamdata);

    [Post(UnifiedApiRouteConstants.FilesRoot + "/send-read-receipt-batch")]
    Task<ApiResponse<SendReadReceiptResultV2>> SendReadReceiptBatch([AliasAs("driveId:guid")] Guid driveId,
        [Body] SendReadReceiptRequestV2 request);

    [Post(UnifiedApiRouteConstants.FilesRoot + "/delete-batch/by-group-id")]
    Task<ApiResponse<DeleteFilesByGroupIdBatchResultV2>> DeleteFilesByGroupIdBatch([AliasAs("driveId:guid")] Guid driveId,
        [Body] DeleteFilesByGroupIdBatchRequestV2 request);

    [Post(UnifiedApiRouteConstants.FilesRoot + "/update-archival-status-batch")]
    Task<ApiResponse<UpdateArchivalStatusBatchResultV2>> UpdateArchivalStatusBatch([AliasAs("driveId:guid")] Guid driveId,
        [Body] UpdateArchivalStatusBatchRequestV2 request);

    [Post(UnifiedApiRouteConstants.FilesRoot + "/update-local-tags-batch")]
    Task<ApiResponse<UpdateLocalTagsBatchResultV2>> UpdateLocalTagsBatch([AliasAs("driveId:guid")] Guid driveId,
        [Body] UpdateLocalTagsBatchRequestV2 request);

    [Post(UnifiedApiRouteConstants.FilesRoot + "/transform-key-headers")]
    Task<ApiResponse<TransformKeyHeadersResultV2>> TransformKeyHeaders([AliasAs("driveId:guid")] Guid driveId,
        [Body] TransformKeyHeadersRequestV2 request);

    [Post(UnifiedApiRouteConstants.FilesRoot + "/soft-delete-batch")]
    Task<ApiResponse<SoftDeleteBatchResultV2>> SoftDeleteBatch([AliasAs("driveId:guid")] Guid driveId,
        [Body] SoftDeleteBatchRequestV2 request);

    [Post(UnifiedApiRouteConstants.FilesRoot + "/hard-delete-batch")]
    Task<ApiResponse<HardDeleteBatchResultV2>> HardDeleteBatch([AliasAs("driveId:guid")] Guid driveId,
        [Body] HardDeleteBatchRequestV2 request);

    [Post(UnifiedApiRouteConstants.FilesRoot + "/delete-batch/by-file-id")]
    Task<ApiResponse<DeleteFileIdBatchResultV2>> DeleteFileIdBatch([AliasAs("driveId:guid")] Guid driveId,
        [Body] DeleteFileIdBatchRequestV2 request);
}