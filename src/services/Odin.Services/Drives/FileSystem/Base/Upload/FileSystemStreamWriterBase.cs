using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Cryptography;
using Odin.Core.Cryptography.Crypto;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Time;
using Odin.Services.Authorization.Acl;
using Odin.Services.Base;
using Odin.Services.Registry;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.Management;
using Odin.Services.Peer;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive.Transfer;
using Odin.Services.Util;
using Odin.Core.Util;

namespace Odin.Services.Drives.FileSystem.Base.Upload;

/// <summary>
/// Enables the writing of file streams from external sources and
/// rule enforcement specific to the type of file system
/// </summary>
public abstract class FileSystemStreamWriterBase : IUploadPartWriter
{
    private readonly TenantContext _tenantContext;


    protected readonly IDriveManager _driveManager;
    private readonly PeerOutgoingTransferService _peerOutgoingTransferService;
    private readonly ILogger _logger;

    /// <summary />
    protected FileSystemStreamWriterBase(
        IDriveFileSystem fileSystem,
        TenantContext tenantContext,
        IDriveManager driveManager,
        PeerOutgoingTransferService peerOutgoingTransferService,
        TenantQuotaGuard quotaGuard,
        ILogger logger)
    {
        FileSystem = fileSystem;

        _tenantContext = tenantContext;
        QuotaGuard = quotaGuard;

        _driveManager = driveManager;
        _peerOutgoingTransferService = peerOutgoingTransferService;
        _logger = logger;
    }

    protected IDriveFileSystem FileSystem { get; }

    protected TenantQuotaGuard QuotaGuard { get; }

    public FileUploadPackage Package { get; private set; }

    public DeferredPayloadHashes PayloadHashes { get; } = new();
    
    public virtual async Task StartUpload(Guid driveId, UploadInstructionSet instructionSet, IOdinContext odinContext)
    {
        OdinValidationUtils.AssertNotNull(instructionSet, nameof(instructionSet));
        instructionSet?.AssertIsValid();

        if (instructionSet!.TransitOptions?.Recipients?.Contains(_tenantContext.HostOdinId) ?? false)
        {
            throw new OdinClientException("Cannot transfer to yourself; what's the point?", OdinClientErrorCode.InvalidRecipient);
        }

        InternalDriveFileId file;
        var overwriteFileId = instructionSet.StorageOptions?.OverwriteFileId.GetValueOrDefault() ?? Guid.Empty;

        // Refuse a caller that cannot write before reading any of the upload; otherwise the size
        // checks at finalize answer 400 to a caller that should get 403. The file system's own
        // override, so a comment drive applies its rule rather than plain Write.
        await FileSystem.Storage.AssertCanWriteToDrive(driveId, odinContext);

        // And one that cannot send it on, before anything is stored: a file committed first stayed behind (#2155)
        if (instructionSet.TransitOptions?.Recipients is { Count: > 0 } recipients)
        {
            PeerOutgoingTransferService.AssertMaySendTo(recipients.ToOdinIdList(), _tenantContext.HostOdinId, odinContext);
        }

        bool isUpdateOperation = false;

        if (overwriteFileId == Guid.Empty)
        {
            //get a new file id
            file = await FileSystem.Storage.CreateInternalFileId(driveId, odinContext);
        }
        else
        {
            isUpdateOperation = true;
            //file to overwrite
            file = new InternalDriveFileId()
            {
                DriveId = driveId,
                FileId = overwriteFileId
            };
        }

        instructionSet.Manifest?.ResetPayloadUiDs();

        this.Package = new FileUploadPackage(file, instructionSet!, isUpdateOperation);
    }

    public virtual async Task AddMetadata(Stream data, IOdinContext odinContext)
    {
        var encrypted = await BoundedRead.ReadAllBytesAsync(data);
        var decryptedJsonBytes = AesCbc.Decrypt(encrypted, odinContext.PermissionsContext.SharedSecretKey, Package.InstructionSet.TransferIv);
        await SetDescriptorAsync(OdinSystemSerializer.Deserialize<UploadFileDescriptor>(decryptedJsonBytes.ToStringFromUtf8Bytes()),
            odinContext);
    }

    private async Task SetDescriptorAsync(UploadFileDescriptor descriptor, IOdinContext odinContext)
    {
        Package.Descriptor = descriptor;

        // Before any payload is read, so a resent file is refused at once instead of after its whole body.
        // FinalizeUploadAsync checks the uniqueId again for a file committed while this one's body arrived; for the
        // global transit id the database's unique index is that guard, answered with the same code (#2085).
        if (!Package.IsUpdateOperation)
        {
            await AssertUniqueIdNotInUseAsync(Package.Descriptor?.FileMetadata?.AppData?.UniqueId, odinContext);
            await AssertGlobalTransitIdNotInUseAsync(Package.Descriptor?.GlobalTransitId, odinContext);
        }
    }

    public virtual async Task AddPayload(string key, string contentTypeFromMultipartSection, Stream data, IOdinContext odinContext)
    {
        await QuotaGuard.AssertCanAddPayloadBytesAsync();

        if (Package.Payloads.Any(p => string.Equals(key, p.PayloadKey, StringComparison.InvariantCultureIgnoreCase)))
        {
            throw new OdinClientException($"Duplicate Payload key with key {key} has already been added",
                OdinClientErrorCode.InvalidUpload);
        }

        var descriptor = Package.InstructionSet.Manifest?.PayloadDescriptors.SingleOrDefault(pd => pd.PayloadKey == key);

        if (null == descriptor)
        {
            throw new OdinClientException($"Cannot find descriptor for payload key {key}", OdinClientErrorCode.InvalidUpload);
        }

        await FileSystem.Storage.AssertPayloadHashPresentIfRequiredAsync(Package.InternalFile.DriveId, key, descriptor.Hash);

        var extension = TenantPathManager.GetBasePayloadFileNameAndExtension(key, descriptor.PayloadUid);
        await using var hashing = descriptor.Hash?.Verifying(key, data);
        var bytesWritten = await FileSystem.Storage.WriteUploadStream(Package.InternalFile, extension,
            QuotaGuard.LimitPayload(hashing ?? data), odinContext);

        if (bytesWritten != data.Length)
        {
            throw new OdinSystemException($"Failed to write all expected data in stream. Wrote {bytesWritten} but should have been {data.Length}");
        }

        // Added before the hash check so CleanupStagingFiles removes the staged bytes on a mismatch
        Package.Payloads.Add(descriptor.PackagePayloadDescriptor(bytesWritten, contentTypeFromMultipartSection));
        PayloadHashes.Written(key, descriptor.Hash, hashing);
    }

    public virtual async Task AddThumbnail(string thumbnailUploadKey, string overrideContentType, Stream data, IOdinContext odinContext)
    {
        data = QuotaGuard.LimitThumbnail(data);
        await QuotaGuard.AssertCanAddPayloadBytesAsync();

        //Note: this assumes you've validated the manifest; so i wont check for duplicates etc

        // if you're adding a thumbnail, there must be a manifest
        var descriptors = Package.InstructionSet.Manifest?.PayloadDescriptors;
        if (null == descriptors)
        {
            throw new OdinClientException("An upload manifest with payload descriptors is required when you're adding thumbnails");
        }

        //find the thumbnail details for the given key
        var result = descriptors.Select(pd =>
        {
            return new
            {
                pd.PayloadKey,
                pd.PayloadUid,
                ThumbnailDescriptor = pd.Thumbnails?.SingleOrDefault(th => th.ThumbnailKey == thumbnailUploadKey)
            };
        }).SingleOrDefault(p => p.ThumbnailDescriptor != null);

        if (null == result)
        {
            throw new OdinClientException(
                $"Error while adding thumbnail; the upload manifest does not " +
                $"have a thumbnail descriptor matching key {thumbnailUploadKey}",
                OdinClientErrorCode.InvalidUpload);
        }

        //TODO: should i validate width and height are > 0?
        string extension = TenantPathManager.GetThumbnailFileNameAndExtension(
            result.PayloadKey,
            result.PayloadUid,
            result.ThumbnailDescriptor.PixelWidth,
            result.ThumbnailDescriptor.PixelHeight
        );

        var bytesWritten = await FileSystem.Storage.WriteUploadStream(Package.InternalFile, extension, data, odinContext);

        if (bytesWritten != data.Length)
        {
            throw new OdinSystemException($"Failed to write all expected data in stream. Wrote {bytesWritten} but should have been {data.Length}");
        }

        Package.Thumbnails.Add(new PackageThumbnailDescriptor()
        {
            PixelHeight = result.ThumbnailDescriptor.PixelHeight,
            PixelWidth = result.ThumbnailDescriptor.PixelWidth,
            ContentType = string.IsNullOrEmpty(result.ThumbnailDescriptor.ContentType?.Trim())
                ? overrideContentType
                : result.ThumbnailDescriptor.ContentType,
            PayloadKey = result.PayloadKey,
            BytesWritten = bytesWritten
        });
    }

    /// <summary>
    /// Processes the instruction set on the specified packaged.  Used when all parts have been uploaded.
    /// </summary>
    public async Task<UploadResult> FinalizeUploadAsync(IOdinContext odinContext)
    {
        // [UploadTiming] Diagnostic: phase breakdown of the finalize step (metadata -> commit -> transit enqueue).
        var phaseSw = System.Diagnostics.Stopwatch.StartNew();

        var (keyHeader, metadata, serverMetadata) = await UnpackMetadata(Package, odinContext);

        if (Package.PayloadsToCopy.Count > 0)
        {
            await AssertMayCopyIntoAsync(keyHeader, metadata, odinContext);
        }

        await this.ValidateUploadCoreAsync(Package, keyHeader, metadata, serverMetadata, odinContext);

        await this.ValidateUnpackedData(Package, keyHeader, metadata, serverMetadata, odinContext);

        _logger.LogInformation(
            "[UploadTiming] Finalize phase: metadata unpack + validation done fileId:{fileId} elapsedMs:{elapsedMs}",
            Package.InternalFile.FileId, phaseSw.ElapsedMilliseconds);

        if (Package.IsUpdateOperation)
        {
            _logger.LogWarning("files/upload with IsUpdateOperation endpoint used.  auth-context: {authContext}", odinContext.AuthContext);

            // Validate the file exists by the File Id
            if (!await FileSystem.Storage.FileExists(Package.InternalFile, odinContext))
            {
                throw new OdinClientException("OverwriteFileId is specified but file does not exist",
                    OdinClientErrorCode.CannotOverwriteNonExistentFile);
            }

            _logger.LogDebug("FinalizeUploadAsync check-point D");

            if (metadata.VersionTag == null)
            {
                throw new OdinClientException("Missing version tag for update operation", OdinClientErrorCode.MissingVersionTag);
            }

            // Loaded at most once, and only when one of the checks below needs it
            ServerFileHeader loadedHeader = null;
            async Task<ServerFileHeader> ExistingFileHeader() =>
                loadedHeader ??= await FileSystem.Storage.GetServerFileHeader(Package.InternalFile, odinContext);

            // If the uniqueId is being changed, validate that uniqueId is not in use by another file
            if (metadata.AppData.UniqueId.HasValue)
            {
                var incomingClientUniqueId = metadata.AppData.UniqueId.Value;
                var existingFileHeader = await ExistingFileHeader();

                var isChangingUniqueId = incomingClientUniqueId != existingFileHeader.FileMetadata.AppData.UniqueId;
                if (isChangingUniqueId)
                {
                    var existingFile = await FileSystem.Query.GetFileByClientUniqueIdForWriting(Package.InternalFile.DriveId, incomingClientUniqueId,
                        odinContext);

                    if (null != existingFile && existingFile.FileId != existingFileHeader.FileMetadata.File.FileId)
                    {
                        _logger.LogDebug(
                            $"It looks like the uniqueId is being changed but a file already exists with ClientUniqueId: [{incomingClientUniqueId}] TargetFileId: [{existingFileHeader.FileMetadata.File.FileId}] Existing fileId:{existingFile.FileId}");
                        throw new OdinClientException(
                            $"It looks like the uniqueId is being changed but a file already exists with ClientUniqueId: [{incomingClientUniqueId}]",
                            OdinClientErrorCode.ExistingFileWithUniqueId);
                    }
                }
            }

            await PayloadHash.AssertIvsRotatedAsync(Package.Payloads, metadata.IsEncrypted, ExistingFileHeader);

            await ProcessExistingFileUpload(Package, keyHeader, metadata, serverMetadata, odinContext);
        }
        else
        {
            await AssertUniqueIdNotInUseAsync(metadata.AppData.UniqueId, odinContext);

            await ProcessNewFileUpload(Package, keyHeader, metadata, serverMetadata, odinContext);
        }

        // [UploadTiming] Diagnostic: time elapsed through the commit-to-storage phase (includes long-term/S3 copy).
        _logger.LogInformation(
            "[UploadTiming] Finalize phase: commit-to-storage done fileId:{fileId} cumulativeMs:{cumulativeMs}",
            Package.InternalFile.FileId, phaseSw.ElapsedMilliseconds);

        var transitSw = System.Diagnostics.Stopwatch.StartNew();
        // A new file on the transient drive sent as transient is there only to be sent, as the outbox decides when it deletes
        // one; one staged without recipients, an overwrite of one, or one not sent as transient is the client's to keep
        var sendsTransientFile = SystemDriveConstants.IsTransientTempDrive(Package.InternalFile.DriveId) && !Package.IsUpdateOperation &&
                                 Package.InstructionSet.TransitOptions is { IsTransient: true, Recipients.Count: > 0 };
        var recipientStatus = sendsTransientFile
            ? await _peerOutgoingTransferService.SendFromTransientDriveAsync(Package.InternalFile, FileSystem,
                () => ProcessTransitInstructions(Package, odinContext), odinContext)
            : await ProcessTransitInstructions(Package, odinContext);
        _logger.LogInformation(
            "[UploadTiming] Finalize phase: transit/outbox enqueue done fileId:{fileId} recipients:{recipients} transitMs:{transitMs} totalFinalizeMs:{totalFinalizeMs}",
            Package.InternalFile.FileId, recipientStatus?.Count ?? 0, transitSw.ElapsedMilliseconds, phaseSw.ElapsedMilliseconds);

        var drive = await _driveManager.GetDriveAsync(Package.InternalFile.DriveId);

        var uploadResult = new UploadResult
        {
            NewVersionTag = metadata.VersionTag.GetValueOrDefault(),
            Updated = DriveStorageServiceBase.UpdatedAfterOwnWrites(Package.InternalFile, metadata.Updated, odinContext),
            VersionUpdated = DriveFileUtility.VersionUpdatedIfAnswered(metadata, odinContext),
            File = new ExternalFileIdentifier
            {
                TargetDrive = drive.TargetDriveInfo,
                FileId = Package.InternalFile.FileId
            },
            GlobalTransitId = metadata.GlobalTransitId,
            RecipientStatus = recipientStatus,
            Payloads = (metadata.Payloads ?? []).Select(PayloadUploadReceipt.From).ToList()
        };

        _logger.LogDebug("Leaving FinalizeUploadAsync");

        return uploadResult;
    }

    /// <summary>
    /// Validates the uploaded data is correct before mapping to its final form.
    /// </summary>
    /// <param name="uploadDescriptor"></param>
    /// <returns></returns>
    protected abstract Task ValidateUploadDescriptor(UploadFileDescriptor uploadDescriptor);

    protected abstract Task ValidateUnpackedData(FileUploadPackage package, KeyHeader keyHeader, FileMetadata metadata,
        ServerMetadata serverMetadata,
        IOdinContext odinContext);

    /// <summary>
    /// Called when the incoming file does not exist on disk.  This is called after core validations are complete
    /// </summary>
    protected abstract Task ProcessNewFileUpload(FileUploadPackage package, KeyHeader keyHeader, FileMetadata metadata,
        ServerMetadata serverMetadata,
        IOdinContext odinContext);

    /// <summary>
    /// Called when then uploaded file exists on disk.  This is called after core validations are complete
    /// </summary>
    protected abstract Task ProcessExistingFileUpload(FileUploadPackage package, KeyHeader keyHeader, FileMetadata metadata,
        ServerMetadata serverMetadata,
        IOdinContext odinContext);

    /// <summary>
    /// Called after the file is uploaded to process how transit will deal w/ the instructions
    /// </summary>
    /// <returns></returns>
    protected abstract Task<Dictionary<string, TransferStatus>> ProcessTransitInstructions(FileUploadPackage package,
        IOdinContext odinContext);

    /// <summary>
    /// Maps the uploaded file to the <see cref="FileMetadata"/> which will be stored on disk,
    /// </summary>
    /// <returns></returns>
    protected abstract Task<FileMetadata> MapUploadToMetadata(FileUploadPackage package, UploadFileDescriptor uploadDescriptor,
        IOdinContext odinContext);

    /// <summary>
    /// A new file's uniqueId must not belong to another file, a tombstone that kept it included
    /// (<see cref="TombstoneOptions.KeepUniqueId"/>), so the upload is refused before its payloads are read. The
    /// database's unique index is the final guard, for two uploads with the same uniqueId at once.
    /// </summary>
    private async Task AssertUniqueIdNotInUseAsync(Guid? uniqueId, IOdinContext odinContext)
    {
        // An empty uniqueId is refused as malformed by the upload's validation
        if (!uniqueId.HasValue || uniqueId == Guid.Empty)
        {
            return;
        }

        var existingFile = await FileSystem.Query.GetFileByClientUniqueIdForWriting(Package.InternalFile.DriveId, uniqueId.Value,
            odinContext);

        if (null != existingFile)
        {
            _logger.LogDebug(
                $"File already exists with ClientUniqueId: [{uniqueId}] Existing fileId:{existingFile.FileId}");

            throw new OdinClientException($"File already exists with ClientUniqueId: [{uniqueId}]",
                OdinClientErrorCode.ExistingFileWithUniqueId);
        }
    }

    /// <summary>
    /// A new file whose payloads, with their thumbnails, are copied on the server from <paramref name="source"/>'s, read
    /// as <paramref name="sourceContext"/> may read it (V2 <c>files/copy</c>): an upload with no bytes in it, so it passes
    /// every check an upload does.  Only the owner's own clients copy within the identity.
    /// </summary>
    public async Task<UploadResult> CopyToNewFileAsync(Guid driveId, InternalDriveFileId source, List<PayloadCopy> payloads,
        UploadFileDescriptor descriptor, IOdinContext sourceContext, IOdinContext odinContext)
    {
        odinContext.Caller.AssertCallerIsOwner();
        OdinValidationUtils.AssertNotEmptyGuid(source.DriveId, nameof(source.DriveId));
        OdinValidationUtils.AssertNotEmptyGuid(source.FileId, nameof(source.FileId));
        OdinValidationUtils.AssertNotNull(descriptor?.FileMetadata, nameof(UploadFileDescriptor.FileMetadata));
        if (payloads is not { Count: > 0 } || payloads.Contains(null))
        {
            throw new OdinClientException("A copy names the payloads it copies", OdinClientErrorCode.InvalidUpload);
        }

        payloads.ForEach(p => p.AssertIsValid());

        var instructionSet = new UploadInstructionSet
        {
            TransferIv = ByteArrayUtil.GetRndByteArray(16), // unused: the descriptor comes decrypted
            Manifest = new UploadManifest
            {
                PayloadDescriptors = payloads.Select(p => new UploadManifestPayloadDescriptor
                {
                    PayloadUpdateOperationType = PayloadUpdateOperationType.AppendOrOverwrite,
                    PayloadKey = p.TargetPayloadKey,
                    DescriptorContent = p.DescriptorContent,
                    PreviewThumbnail = p.PreviewThumbnail
                }).ToList()
            }
        };

        await StartUpload(driveId, instructionSet, odinContext);
        await SetDescriptorAsync(descriptor, odinContext);
        await AddPayloadsToCopyAsync(source, payloads, sourceContext);
        return await FinalizeUploadAsync(odinContext);
    }

    /// <summary>
    /// Adds the payloads to copy to the package as if they had been uploaded, so every check an uploaded payload passes
    /// they pass too. Their bytes are copied as the file is committed.
    /// </summary>
    private async Task AddPayloadsToCopyAsync(InternalDriveFileId source, List<PayloadCopy> payloads, IOdinContext sourceContext)
    {
        var bytesToCopy = 0L;
        foreach (var copy in payloads)
        {
            var descriptor = Package.InstructionSet.Manifest.GetPayloadDescriptor(copy.TargetPayloadKey);
            var payloadToCopy = await FileSystem.Storage.GetPayloadToCopyAsync(source, copy.SourcePayloadKey,
                Package.InternalFile.DriveId, Package.Descriptor.FileMetadata.IsEncrypted, sourceContext);
            var stored = payloadToCopy.Descriptor;
            await FileSystem.Storage.AssertPayloadHashPresentIfRequiredAsync(Package.InternalFile.DriveId, descriptor.PayloadKey, stored.Hash);

            var payload = descriptor.PackagePayloadDescriptor(stored.BytesWritten, stored.ContentType);
            payload.Iv = stored.Iv;
            payload.Hash = stored.Hash;
            payload.DescriptorContent ??= stored.DescriptorContent;
            payload.PreviewThumbnail ??= stored.PreviewThumbnail;
            Package.Payloads.Add(payload);
            Package.PayloadsToCopy.Add(descriptor.PayloadKey, payloadToCopy);

            Package.Thumbnails.AddRange((stored.Thumbnails ?? []).Select(thumbnail => new PackageThumbnailDescriptor
            {
                PayloadKey = descriptor.PayloadKey,
                PixelWidth = thumbnail.PixelWidth,
                PixelHeight = thumbnail.PixelHeight,
                ContentType = thumbnail.ContentType,
                BytesWritten = thumbnail.BytesWritten
            }));
            bytesToCopy += stored.BytesWritten + (stored.Thumbnails?.Sum(thumbnail => thumbnail.BytesWritten) ?? 0);
        }

        await QuotaGuard.AssertCanAddPayloadBytesAsync(bytesToCopy);
    }

    /// <summary>
    /// A copy has the source's file key, so with its IV too their contents would be encrypted alike.  And the commit
    /// copies the payloads before it locks the key header, so a caller who may not lock it is refused here, before anything
    /// is copied.
    /// </summary>
    private async Task AssertMayCopyIntoAsync(KeyHeader keyHeader, FileMetadata metadata, IOdinContext odinContext)
    {
        if (!metadata.IsEncrypted)
        {
            return;
        }

        foreach (var payloadToCopy in Package.PayloadsToCopy.Values)
        {
            KeyHeader.AssertIvRotated(keyHeader.Iv, payloadToCopy.KeyHeaderIv);
        }

        await FileSystem.Storage.EncryptKeyHeader(Package.InternalFile.DriveId, keyHeader, odinContext);
    }

    /// <summary>
    /// A global transit id the client picked must not belong to a file on the drive, deleted or not: it stays in the
    /// index (<see cref="UploadFileDescriptor.GlobalTransitId"/>).  Asked before the body is read; at the commit the
    /// database's unique index is the guard, and DriveQuery answers its clash with the same code.
    /// </summary>
    private async Task AssertGlobalTransitIdNotInUseAsync(Guid? globalTransitId, IOdinContext odinContext)
    {
        // An empty one, or one on a comment, is refused when the descriptor is unpacked, with no lookup
        if (globalTransitId is not { } gtid || gtid == Guid.Empty || FileSystem.Storage.GetFileSystemType() != FileSystemType.Standard)
        {
            return;
        }

        if (await FileSystem.Query.GlobalTransitIdInUseAsync(Package.InternalFile.DriveId, gtid, odinContext))
        {
            throw new OdinClientException($"A file already has the global transit id {gtid}",
                OdinClientErrorCode.ExistingFileWithGlobalTransitId);
        }
    }

    private static void AssertNoSharesNorGlobalTransitId(UploadFileDescriptor uploadDescriptor)
    {
        if (uploadDescriptor.Shares is { Count: > 0 } || uploadDescriptor.GlobalTransitId.HasValue)
        {
            throw new OdinClientException("Only a new file's upload carries shares or names its global transit id",
                OdinClientErrorCode.ArgumentError);
        }
    }

    /// <summary>
    /// A client names a new file's global transit id only where nothing of it reaches a feed, whose copies are found by
    /// global transit id alone: on a Private Share drive (zero knowledge, so never sent), or a deposit sent from the
    /// transient drive, which the drives that distribute to feeds don't take.  And it is the id the recipient's copy
    /// gets: not with another one for it (<see cref="TransitOptions.OverrideRemoteGlobalTransitId"/>).
    /// </summary>
    private async Task AssertMayNameGlobalTransitIdAsync(Guid gtid, FileUploadPackage package, EncryptedKeyHeader keyHeader)
    {
        OdinValidationUtils.AssertNotEmptyGuid(gtid, nameof(UploadFileDescriptor.GlobalTransitId));

        var driveId = package.InternalFile.DriveId;
        var deposit = SystemDriveConstants.IsTransientTempDrive(driveId) && keyHeader.IsSealed();
        if (!deposit && !(await _driveManager.GetDriveAsync(driveId, true)).IsSelectiveShare)
        {
            throw new OdinClientException("A new file names its global transit id only on a Private Share drive, or as a deposit " +
                                          "sent from the transient drive", OdinClientErrorCode.ArgumentError);
        }

        if (package.InstructionSet.TransitOptions?.OverrideRemoteGlobalTransitId != null)
        {
            throw new OdinClientException("A new file names one global transit id, not another for its recipient's copy",
                OdinClientErrorCode.ArgumentError);
        }
    }

    protected virtual async Task<(KeyHeader keyHeader, FileMetadata metadata, ServerMetadata serverMetadata)> UnpackMetadata(
        FileUploadPackage package,
        IOdinContext odinContext)
    {
        if (package.InstructionSet.StorageOptions.StorageIntent == StorageIntent.MetadataOnly)
        {
            return await UnpackForMetadataUpdate(package, package.Descriptor, odinContext);
        }

        if (package.InstructionSet.StorageOptions.StorageIntent == StorageIntent.NewFileOrOverwrite)
        {
            return await UnpackMetadataForNewFileOrOverwrite(package, package.Descriptor, odinContext);
        }

        throw new OdinSystemException("Unhandled storage intent");
    }

    protected async Task<Dictionary<string, TransferStatus>> ProcessTransitBasic(FileUploadPackage package, FileSystemType fileSystemType,
        IOdinContext odinContext)
    {
        Dictionary<string, TransferStatus> recipientStatus = null;

        var transitOptions = package.InstructionSet.TransitOptions;
        if (null == transitOptions)
        {
            return new Dictionary<string, TransferStatus>();
        }

        if (transitOptions.Recipients?.Any() ?? false)
        {
            recipientStatus = await _peerOutgoingTransferService.SendFile(package.InternalFile,
                package.InstructionSet.TransitOptions,
                TransferFileType.Normal,
                fileSystemType, 
                odinContext,
                shares: package.Shares,
                // Nothing of a transient file stays here, so its client names the tag of the recipient's copy
                expectedVersionTag: transitOptions.IsTransient ? package.Descriptor.FileMetadata.VersionTag : null,
                tellSendersClient: SystemDriveConstants.IsTransientTempDrive(package.InternalFile.DriveId));

            return recipientStatus;
        }

        // Added for community support to allow a collab identity to
        // send a peer notification when the owner uploads a file
        if (transitOptions.UseAppNotification && (transitOptions.AppNotificationOptions.Recipients?.Any() ?? false))
        {
            var drive = await _driveManager.GetDriveAsync(package.InternalFile.DriveId, true);
            if (!drive.IsCollaborationDrive() || !drive.AllowSubscriptions)
            {
                throw new OdinClientException("App notification recipients can only be specified if the drive is a " +
                                              "collaboration drive and allows subscriptions");
            }

            await _peerOutgoingTransferService.SendPeerPushNotification(
                transitOptions.AppNotificationOptions,
                package.InternalFile.DriveId,
                odinContext);
        }

        return recipientStatus;
    }

    public async Task CleanupStagingFiles(IOdinContext odinContext)
    {
        if (Package?.InternalFile != null)
        {
            // use the descriptors from the package as they would have been uploaded to the upload folder
            var descriptors = Package.GetFinalPayloadDescriptors();
            await FileSystem.Storage.CleanupUploadTemporaryFiles(Package.InternalFile, descriptors, odinContext);
        }
    }

    private async Task<(KeyHeader keyHeader, FileMetadata metadata, ServerMetadata serverMetadata)> UnpackMetadataForNewFileOrOverwrite(
        FileUploadPackage package,
        UploadFileDescriptor uploadDescriptor, IOdinContext odinContext)
    {
        var transferKeyEncryptedKeyHeader = uploadDescriptor!.EncryptedKeyHeader;

        if (null == transferKeyEncryptedKeyHeader)
        {
            throw new OdinClientException("Failure to unpack upload metadata, invalid transfer key header",
                OdinClientErrorCode.InvalidKeyHeader);
        }

        // A new standard file only: an overwrite keeps the file key (decision 7), so its shares stay valid as they are, and
        // a comment follows its file's shares; the global transit id the shares may be bound to is the new file's
        if (FileSystem.Storage.GetFileSystemType() != FileSystemType.Standard || package.IsUpdateOperation)
        {
            AssertNoSharesNorGlobalTransitId(uploadDescriptor);
        }

        if (uploadDescriptor.Shares is { Count: > 0 })
        {
            package.Shares = uploadDescriptor.Shares;
        }

        if (uploadDescriptor.GlobalTransitId is { } gtid)
        {
            await AssertMayNameGlobalTransitIdAsync(gtid, package, transferKeyEncryptedKeyHeader);
        }

        KeyHeader keyHeader = uploadDescriptor.FileMetadata.IsEncrypted
            ? await ZkDriveFiles.OpenForWriteAsync(transferKeyEncryptedKeyHeader, package.InternalFile.DriveId,
                FileSystem.Storage.GetFileSystemType(), _driveManager, odinContext)
            : KeyHeader.Empty();

        await ValidateUploadDescriptor(uploadDescriptor);

        var metadata = await MapUploadToMetadata(package, uploadDescriptor, odinContext);
        metadata.Validate(odinContext.Tenant);
        
        var serverMetadata = new ServerMetadata
        {
            AccessControlList = uploadDescriptor.FileMetadata.AccessControlList,
            AllowDistribution = uploadDescriptor.FileMetadata.AllowDistribution,
            OriginalRecipientCount = package.InstructionSet.TransitOptions?.Recipients?.Count ?? 0
        };

        return (keyHeader, metadata, serverMetadata);
    }

    /// <returns>
    /// The new IV with an all-zero AES key, which the stored file key joins; or, on a zero-knowledge
    /// drive, the new key header itself (<see cref="ClientLockedKeyHeader"/>), stored as sent
    /// </returns>
    /// <remarks>For an unencrypted file the key header is empty, and never read.</remarks>
    private async Task<(KeyHeader keyHeader, FileMetadata metadata, ServerMetadata serverMetadata)> UnpackForMetadataUpdate(
        FileUploadPackage package, UploadFileDescriptor uploadDescriptor, IOdinContext odinContext)
    {
        AssertNoSharesNorGlobalTransitId(uploadDescriptor);

        var keyHeader = KeyHeader.Empty();

        if (uploadDescriptor.FileMetadata.IsEncrypted)
        {
            var transferKeyEncryptedKeyHeader = uploadDescriptor!.EncryptedKeyHeader;

            keyHeader = await ZkDriveFiles.OpenForWriteAsync(transferKeyEncryptedKeyHeader, package.InternalFile.DriveId,
                FileSystem.Storage.GetFileSystemType(), _driveManager, odinContext);

            if (!ByteArrayUtil.IsStrongKey(keyHeader.Iv))
            {
                throw new OdinClientException($"You must specify a new IV when storage intent is {StorageIntent.MetadataOnly}",
                    OdinClientErrorCode.MalformedMetadata);
            }

            // A zero-knowledge drive's key header is stored as sent; any other carries only the new IV
            if (keyHeader is not ClientLockedKeyHeader &&
                !ByteArrayUtil.EquiByteArrayCompare(keyHeader.AesKey.GetKey(), Guid.Empty.ToByteArray()))
            {
                throw new OdinClientException(
                    $"You must specify a 16-byte all-zero Aes Key when file is encrypted and  storage intent is {StorageIntent.MetadataOnly}",
                    OdinClientErrorCode.MalformedMetadata);
            }
        }

        await ValidateUploadDescriptor(uploadDescriptor);

        var metadata = await MapUploadToMetadata(package, uploadDescriptor, odinContext);
        metadata.Validate(odinContext.Tenant);

        if (metadata.Payloads?.Any() ?? false)
        {
            throw new OdinClientException($"Cannot specify additional payloads when storage intent is {StorageIntent.MetadataOnly}",
                OdinClientErrorCode.MalformedMetadata);
        }
        
        if (metadata.DataSource != null)
        {
            throw new OdinClientException($"Cannot specify DataSource when storage intent is {StorageIntent.MetadataOnly}", 
                OdinClientErrorCode.CannotModifyRemotePayloadIdentity);
        }
        
        var serverMetadata = new ServerMetadata()
        {
            AccessControlList = uploadDescriptor.FileMetadata.AccessControlList,
            AllowDistribution = uploadDescriptor.FileMetadata.AllowDistribution
        };

        return (keyHeader, metadata, serverMetadata);
    }

    /// <summary>
    /// Validates rules that apply to all files; regardless of being comment, standard, or some other type we've not yet conceived
    /// </summary>
    private async Task ValidateUploadCoreAsync(FileUploadPackage package, KeyHeader keyHeader, FileMetadata metadata,
        ServerMetadata serverMetadata, IOdinContext odinContext)
    {
        var drive = await _driveManager.GetDriveAsync(package.InternalFile.DriveId, true);

        // Before anything is stored, whatever the storage intent
        ZkDriveFiles.AssertNotSent(drive, package.InstructionSet.TransitOptions?.Recipients);

        if (null == serverMetadata.AccessControlList)
        {
            throw new OdinClientException("Access control list must be specified", OdinClientErrorCode.MissingUploadData);
        }

        serverMetadata.AccessControlList.AssertGivenGroupIsDefined();
        serverMetadata.AccessControlList.Validate();

        if (serverMetadata.AccessControlList.RequiredSecurityGroup == SecurityGroupType.Anonymous && metadata.IsEncrypted)
        {
            //Note: dont allow anonymously accessible encrypted files because we wont have a client shared secret to secure the key header
            throw new OdinClientException("Cannot upload an encrypted file that is accessible to anonymous visitors",
                OdinClientErrorCode.CannotUploadEncryptedFileForAnonymous);
        }

        if (serverMetadata.AccessControlList.RequiredSecurityGroup == SecurityGroupType.Authenticated && metadata.IsEncrypted)
        {
            throw new OdinClientException("Cannot upload an encrypted file that is accessible to authenticated visitors",
                OdinClientErrorCode.CannotUploadEncryptedFileForAnonymous);
        }

        if (metadata.Payloads?.Any() ?? false)
        {
            var hasInvalidPayloads = metadata.Payloads.Any(pd => !pd.IsValid());
            if (hasInvalidPayloads)
            {
                throw new OdinClientException("One or more payload descriptors is invalid", OdinClientErrorCode.InvalidFile);
            }

            if (!metadata.IsEncrypted && Package.GetPayloadsWithValidIVs().Any())
            {
                throw new OdinClientException("All payload IVs must be 0 bytes when server file header is not encrypted",
                    OdinClientErrorCode.InvalidUpload);
            }

            if (metadata.IsEncrypted && !Package.Payloads.All(p => p.HasStrongIv()))
            {
                throw new OdinClientException("When the file is encrypted and you've added one or more payloads, you must specify a valid payload IV of 16 bytes for each payload",
                    OdinClientErrorCode.InvalidUpload);
            }
        }

        SelectiveShareDrives.AssertAclFitsDrive(drive, serverMetadata.AccessControlList);

        // The final descriptors: uploaded payloads, or the manifest's when the payloads are remote
        PayloadHash.AssertValid(metadata.Payloads, metadata.IsEncrypted);

        if (metadata.AppData.UniqueId.HasValue)
        {
            if (metadata.AppData.UniqueId.Value == Guid.Empty)
            {
                throw new OdinClientException("UniqueId cannot be an empty Guid (all zeros)", OdinClientErrorCode.MalformedMetadata);
            }
        }

        // A positive Ttl is an absolute UnixTimeUtc in MILLISECONDS. Rejecting one that is already in
        // the past is what catches the obvious mistake of passing seconds: a seconds-since-epoch value
        // read as milliseconds lands in 1970, so it would otherwise upload a file that is born dead.
        if (FileTtl.IsAbsolute(metadata.Ttl) && FileTtl.HasExpired(metadata.Ttl, UnixTimeUtc.Now()))
        {
            throw new OdinClientException(
                "Ttl is an absolute UnixTimeUtc in milliseconds and must be in the future; " +
                "use FileTtl.After/AfterFirstRead to build one",
                OdinClientErrorCode.ArgumentError);
        }

        if (package.InstructionSet.StorageOptions.StorageIntent == StorageIntent.NewFileOrOverwrite)
        {
            if (metadata.PayloadsAreRemote && package.GetFinalPayloadDescriptors(fromManifest: false).Any())
            {
                throw new OdinClientException("Payload content cannot be uploaded when RemotePayloadIdentity is set",
                    OdinClientErrorCode.InvalidPayloadContent);
            }
            
            if (metadata.PayloadsAreRemote && !package.GetFinalPayloadDescriptors(fromManifest: true).Any())
            {
                throw new OdinClientException("At least one payload descriptor is required when RemotePayloadIdentity is set",
                    OdinClientErrorCode.MissingPayloadKeys);
            }
            
            if (keyHeader is ClientLockedKeyHeader { IsSealed: true } sealedKeyHeader)
            {
                // Where it may go was checked as it was opened (ZkDriveFiles.OpenForWrite)
                sealedKeyHeader.Locked.AssertValidSealed();
            }
            else if (metadata.IsEncrypted && keyHeader is not ClientLockedKeyHeader) // checked unopened (AssertValidZkDrive)
            {
                if (ByteArrayUtil.IsStrongKey(keyHeader.Iv) == false || ByteArrayUtil.IsStrongKey(keyHeader.AesKey.GetKey()) == false)
                {
                    throw new OdinClientException("Payload is set as encrypted but the encryption key is too simple",
                        code: OdinClientErrorCode.InvalidKeyHeader);
                }
            }
        }

        metadata.Validate(odinContext.Tenant);
    }
}