using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Storage;
using Odin.Services.Authorization.Acl;
using Odin.Services.Base;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Drives.Management;
using Odin.Services.Drives.Shares;
using Odin.Services.Peer;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive.Transfer;
using Odin.Services.Registry;
using Odin.Services.Util;

namespace Odin.Services.Drives.FileSystem.Standard;

/// <summary />
public class StandardFileStreamWriter : FileSystemStreamWriterBase
{
    /// <summary />
    public StandardFileStreamWriter(
        StandardFileSystem fileSystem,
        TenantContext tenantContext,
        PeerOutgoingTransferService peerOutgoingTransferService,
        IDriveManager driveManager,
        TenantQuotaGuard quotaGuard,
        DriveShareService shares,
        ILogger<StandardFileStreamWriter> logger)
        : base(fileSystem, tenantContext, driveManager, peerOutgoingTransferService, quotaGuard, logger)
    {
        _shares = shares;
    }

    private readonly DriveShareService _shares;

    protected override Task ValidateUploadDescriptor(UploadFileDescriptor uploadDescriptor)
    {
        if (ReservedFileTypes.IsInReservedRange(uploadDescriptor.FileMetadata.AppData.FileType))
        {
            throw new OdinClientException(
                $"Cannot upload file with reserved file type; range is {ReservedFileTypes.Start} - {ReservedFileTypes.End}",
                OdinClientErrorCode.CannotUseReservedFileType);
        }

        if (uploadDescriptor.FileMetadata.ReferencedFile?.HasValue() ?? false)
        {
            throw new OdinClientException($"{nameof(uploadDescriptor.FileMetadata.ReferencedFile)} cannot be used with standard file types",
                OdinClientErrorCode.CannotUseReferencedFileOnStandardFiles);
        }
        
        uploadDescriptor.FileMetadata.DataSource?.Validate();

        return Task.CompletedTask;
    }

    protected override async Task ValidateUnpackedData(FileUploadPackage package, KeyHeader keyHeader, FileMetadata metadata,
        ServerMetadata serverMetadata,
        IOdinContext odinContext)
    {
        await AssertMayCopyIntoAsync(package, keyHeader, metadata, odinContext);

        if (package.Shares is not { Count: > 0 } shares)
        {
            return;
        }

        // A member's new file for a peer's Private Share drive: its shares go with it, and the owner's server checks them (section 7)
        if (SystemDriveConstants.IsTransientTempDrive(package.InternalFile.DriveId))
        {
            DriveShareService.AssertSentShares(shares, metadata.IsEncrypted);
            return;
        }

        await _shares.AssertUploadMayShareAsync(package.InternalFile.DriveId, shares, metadata.IsEncrypted, odinContext);

        SelectiveShareDrives.LiftForShares(serverMetadata.AccessControlList);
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
        if (payloads?.Contains(null) == true)
        {
            throw new OdinClientException("A payload to copy is missing", OdinClientErrorCode.InvalidUpload);
        }

        payloads?.ForEach(p => p.AssertIsValid());

        // No list copies every payload under its own key
        var toCopy = payloads is { Count: > 0 }
            ? payloads
            : null;
        var stored = await FileSystem.Storage.GetPayloadsToCopyAsync(source, toCopy?.Select(p => p.SourcePayloadKey), driveId,
            descriptor.FileMetadata.IsEncrypted, sourceContext);
        if (stored.Count == 0)
        {
            throw new OdinClientException("The file to copy has no payloads", OdinClientErrorCode.InvalidUpload);
        }

        var copies = stored.Select((payloadToCopy, i) => (Stored: payloadToCopy, Descriptor: new UploadManifestPayloadDescriptor
        {
            PayloadUpdateOperationType = PayloadUpdateOperationType.AppendOrOverwrite,
            PayloadKey = toCopy?[i].TargetPayloadKey ?? payloadToCopy.Descriptor.Key,
            DescriptorContent = toCopy?[i].DescriptorContent
        })).ToList();

        var instructionSet = new UploadInstructionSet
        {
            TransferIv = ByteArrayUtil.GetRndByteArray(16), // unused: the descriptor comes decrypted
            Manifest = new UploadManifest { PayloadDescriptors = copies.Select(c => c.Descriptor).ToList() }
        };

        await StartUpload(driveId, instructionSet, odinContext);
        await SetDescriptorAsync(descriptor, odinContext);
        await AddPayloadsToCopyAsync(copies);
        return await FinalizeUploadAsync(odinContext);
    }

    /// <summary>
    /// Adds the payloads to copy to the package as if they had been uploaded, so every check an uploaded payload passes
    /// they pass too. Their bytes are copied as the file is committed.
    /// </summary>
    private async Task AddPayloadsToCopyAsync(List<(PayloadToCopy Stored, UploadManifestPayloadDescriptor Descriptor)> copies)
    {
        var bytesToCopy = 0L;
        foreach (var (payloadToCopy, descriptor) in copies)
        {
            var from = payloadToCopy.Descriptor;
            await FileSystem.Storage.AssertPayloadHashPresentIfRequiredAsync(Package.InternalFile.DriveId, descriptor.PayloadKey, from.Hash);

            var payload = descriptor.PackagePayloadDescriptor(from.BytesWritten, from.ContentType);
            payload.Iv = from.Iv;
            payload.Hash = from.Hash;
            payload.DescriptorContent ??= from.DescriptorContent;
            payload.PreviewThumbnail = from.PreviewThumbnail;
            Package.Payloads.Add(payload);
            Package.PayloadsToCopy.Add(descriptor.PayloadKey, payloadToCopy);

            Package.Thumbnails.AddRange((from.Thumbnails ?? []).Select(thumbnail => new PackageThumbnailDescriptor
            {
                PayloadKey = descriptor.PayloadKey,
                PixelWidth = thumbnail.PixelWidth,
                PixelHeight = thumbnail.PixelHeight,
                ContentType = thumbnail.ContentType,
                BytesWritten = thumbnail.BytesWritten
            }));
            bytesToCopy += from.BytesWritten + (from.Thumbnails?.Sum(thumbnail => thumbnail.BytesWritten) ?? 0);
        }

        await QuotaGuard.AssertCanAddPayloadBytesAsync(bytesToCopy);
    }

    /// <summary>
    /// A copy has the source's file key, so with its IV too their contents would be encrypted alike.  And the commit
    /// copies the payloads before it locks the key header, so a caller who may not lock it is refused here, before anything
    /// is copied.
    /// </summary>
    private async Task AssertMayCopyIntoAsync(FileUploadPackage package, KeyHeader keyHeader, FileMetadata metadata,
        IOdinContext odinContext)
    {
        if (package.PayloadsToCopy.Count == 0 || !metadata.IsEncrypted)
        {
            return;
        }

        foreach (var payloadToCopy in package.PayloadsToCopy.Values)
        {
            KeyHeader.AssertIvRotated(keyHeader.Iv, payloadToCopy.KeyHeaderIv);
        }

        var drive = await _driveManager.GetDriveAsync(package.InternalFile.DriveId, failIfInvalid: true);
        if (keyHeader is ClientLockedKeyHeader locked)
        {
            ZkDriveFiles.AssertDriveTakes(drive, locked.Type, FileSystemType.Standard);
            return;
        }

        ZkDriveFiles.AssertDriveTakes(drive, EncryptionType.Aes, FileSystemType.Standard);
        using var storageKey = odinContext.PermissionsContext.GetDriveStorageKey(drive.Id);
        drive.AssertValidStorageKey(storageKey);
    }

    protected override async Task ProcessNewFileUpload(FileUploadPackage package, KeyHeader keyHeader, FileMetadata metadata,
        ServerMetadata serverMetadata,
        IOdinContext odinContext)
    {
        // The shares in the header's transaction, so the file is never seen half shared (section 4)
        var writeShares = package.Shares is { Count: > 0 } shares && !SystemDriveConstants.IsTransientTempDrive(package.InternalFile.DriveId)
            ? _shares.UploadSharesWriter(package.InternalFile, shares)
            : null;
        await FileSystem.Storage.CommitNewFile(package.InternalFile, keyHeader, metadata, serverMetadata, false,
            odinContext, sourceArea: StagingArea.Upload, markComplete: writeShares, payloadsToCopy: package.PayloadsToCopy);
    }

    protected override async Task ProcessExistingFileUpload(FileUploadPackage package, KeyHeader keyHeader, FileMetadata metadata,
        ServerMetadata serverMetadata, IOdinContext odinContext)
    {
        if (package.InstructionSet.StorageOptions.StorageIntent == StorageIntent.MetadataOnly)
        {
            await FileSystem.Storage.OverwriteMetadata(
                keyHeader,
                targetFile: package.InternalFile,
                newMetadata: metadata,
                newServerMetadata: serverMetadata,
                odinContext: odinContext);

            return;
        }

        if (package.InstructionSet.StorageOptions.StorageIntent == StorageIntent.NewFileOrOverwrite)
        {
            await FileSystem.Storage.OverwriteFile(
                originFile: package.InternalFile,
                targetFile: package.InternalFile,
                keyHeader: keyHeader,
                newMetadata: metadata,
                serverMetadata: serverMetadata,
                ignorePayload: false,
                odinContext: odinContext,
                markComplete: null,
                sourceArea: StagingArea.Upload);

            return;
        }

        throw new OdinSystemException("Unhandled Storage Intent");
    }

    protected override async Task<Dictionary<string, TransferStatus>> ProcessTransitInstructions(FileUploadPackage package,
        IOdinContext odinContext)
    {
        return await ProcessTransitBasic(package, FileSystemType.Standard, odinContext);
    }

    protected override Task<FileMetadata> MapUploadToMetadata(FileUploadPackage package, UploadFileDescriptor uploadDescriptor,
        IOdinContext odinContext)
    {
        var dataSource = uploadDescriptor.FileMetadata.DataSource;
        var metadata = new FileMetadata()
        {
            File = package.InternalFile,
            GlobalTransitId = uploadDescriptor.GlobalTransitId ?? Guid.NewGuid(),

            //Note: this intentionally does not map ReferenceToFile; this can only be done through the comment system
            // ReferencedFile = null,

            //TODO: need an automapper *sigh
            AppData = new AppFileMetaData()
            {
                UniqueId = uploadDescriptor.FileMetadata.AppData.UniqueId,
                Tags = uploadDescriptor.FileMetadata.AppData.Tags,
                FileType = uploadDescriptor.FileMetadata.AppData.FileType,
                DataType = uploadDescriptor.FileMetadata.AppData.DataType,
                UserDate = uploadDescriptor.FileMetadata.AppData.UserDate,
                GroupId = uploadDescriptor.FileMetadata.AppData.GroupId,
                ArchivalStatus = uploadDescriptor.FileMetadata.AppData.ArchivalStatus,
                Content = uploadDescriptor.FileMetadata.AppData.Content,
                PreviewThumbnail = uploadDescriptor.FileMetadata.AppData.PreviewThumbnail
            },

            IsEncrypted = uploadDescriptor.FileMetadata.IsEncrypted,
            SenderOdinId = odinContext.GetCallerOdinIdOrFail(),
            OriginalAuthor = odinContext.GetCallerOdinIdOrFail(),
            VersionTag = uploadDescriptor.FileMetadata.VersionTag,
            DataSource = dataSource,
            Ttl = uploadDescriptor.FileMetadata.Ttl,

            Payloads = package.GetFinalPayloadDescriptors(fromManifest: dataSource?.PayloadsAreRemote ?? false)
        };

        return Task.FromResult(metadata);
    }
}