using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Bitcoin.BitcoinUtilities;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Cryptography;
using Odin.Core.Cryptography.Crypto;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Services.Authorization.Acl;
using Odin.Services.Base;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Drives.Management;
using Odin.Services.Peer;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive.Transfer;
using Odin.Services.Registry;
using Odin.Services.Util;
using Odin.Core.Util;

namespace Odin.Services.Drives.FileSystem.Base.Update;

/// <summary>
/// Enables the update of file streams from external sources and
/// rule enforcement specific to the type of file system
/// </summary>
public abstract class FileSystemUpdateWriterBase : IUploadPartWriter
{
    protected readonly IDriveManager _driveManager;
    private readonly PeerOutgoingTransferService _peerOutgoingTransferService;
    private readonly ILogger _logger;

    /// <summary />
    protected FileSystemUpdateWriterBase(IDriveFileSystem fileSystem, IDriveManager driveManager,
        PeerOutgoingTransferService peerOutgoingTransferService,
        TenantQuotaGuard quotaGuard,
        ILogger logger)
    {
        FileSystem = fileSystem;
        _driveManager = driveManager;
        _peerOutgoingTransferService = peerOutgoingTransferService;
        QuotaGuard = quotaGuard;
        _logger = logger;
    }

    protected IDriveFileSystem FileSystem { get; }

    protected TenantQuotaGuard QuotaGuard { get; }

    internal FileUpdatePackage Package { get; private set; }

    public DeferredPayloadHashes PayloadHashes { get; } = new();

    public virtual async Task StartFileUpdateAsync(FileUpdateInstructionSet instructionSet, FileSystemType fileSystemType,
        IOdinContext odinContext)
    {
        OdinValidationUtils.AssertNotNull(instructionSet, nameof(instructionSet));
        instructionSet.AssertIsValid();
        // Before anything is stored: a peer update committed to the transient drive first stayed behind (#2155)
        var sending = instructionSet.Recipients is { Count: > 0 };
        if (sending)
        {
            PeerOutgoingTransferService.AssertMaySendTo(instructionSet.Recipients, odinContext.Tenant, odinContext);
        }

        instructionSet.Manifest.ResetPayloadUiDs();

        if (instructionSet.Locale == UpdateLocale.Local)
        {
            // instructionSet.File.AssertIsValid(expectedType: FileIdentifierType.File);
            instructionSet.File.AssertIsValid();

            //  There must be a local file that will be updated - then sent out to recipients
            //  the outbox is used, and we can write the result to the local file in the transfer history

            // resolve the file by one of the specified Ids

            var fileId = await ResolveLocalFileId(instructionSet.File, odinContext);

            if (null == fileId)
            {
                throw new OdinClientException("Cannot resolve file", OdinClientErrorCode.InvalidFile);
            }
            
            // File to overwrite
            InternalDriveFileId file = new InternalDriveFileId()
            {
                DriveId = instructionSet.File.TargetDrive.Alias,
                FileId = fileId.GetValueOrDefault()
            };

            // Before anything is stored: a file with no global transit id can't be sent, and the update was
            // committed before the send found that out (#2160). A missing file is left to the update to report.
            FileIdentifier peerTarget = null;
            if (sending)
            {
                var header = await FileSystem.Storage.GetServerFileHeader(file, odinContext, confirmAMiss: true);
                peerTarget = new FileIdentifier
                {
                    GlobalTransitId = header?.FileMetadata.GlobalTransitId,
                    TargetDrive = instructionSet.File.TargetDrive
                };
                if (header != null)
                {
                    peerTarget.AssertIsValidPeerTarget();
                }
            }

            this.Package = new FileUpdatePackage(file)
            {
                InstructionSet = instructionSet,
                FileSystemType = fileSystemType,
                PeerTarget = peerTarget
            };

            return;
        }

        if (instructionSet.Locale == UpdateLocale.Peer)
        {
            //Note: there is no local file.  everything is enqueued to the transient temp drive
            OdinValidationUtils.AssertValidRecipientList(instructionSet.Recipients, false, odinContext.Tenant);
            instructionSet.File.AssertIsValidPeerTarget();

            InternalDriveFileId file = new InternalDriveFileId()
            {
                DriveId = SystemDriveConstants.TransientTempDrive.Alias,
                FileId = Guid.NewGuid() // Note: in the case of peer, there is no local file so we just put a random value in here that will never be used
            };

            this.Package = new FileUpdatePackage(file)
            {
                InstructionSet = instructionSet,
                FileSystemType = fileSystemType,
                PeerTarget = instructionSet.File
            };
            return;
        }

        throw new NotImplementedException("Unhandled locale specified");
    }

    private async Task<Guid?> ResolveLocalFileId(FileIdentifier fileIdentifier, IOdinContext odinContext)
    {
        var type = fileIdentifier.GetFileIdentifierType();
        switch (type)
        {
            case FileIdentifierType.File:
                return fileIdentifier.FileId;

            case FileIdentifierType.GlobalTransitId:
                var fileByGlobalTransitId = await FileSystem.Query.GetFileByGlobalTransitId(fileIdentifier.TargetDrive.Alias,
                    fileIdentifier.GlobalTransitId.GetValueOrDefault(), odinContext, confirmAMiss: true);
                return fileByGlobalTransitId?.FileId;

            case FileIdentifierType.UniqueId:
                var fileByClientUniqueId = await FileSystem.Query.GetFileByClientUniqueIdForWriting(fileIdentifier.TargetDrive.Alias,
                    fileIdentifier.UniqueId.GetValueOrDefault(), odinContext, confirmAMiss: true);
                return fileByClientUniqueId?.FileId;
            default:
                throw new OdinClientException("Unknown file identifier");
        }
    }

    public virtual async Task AddMetadata(Stream data)
    {
        Package.Metadata = await BoundedRead.ReadAllBytesAsync(data);
    }

    public virtual async Task AddPayload(string key, string contentTypeFromMultipartSection, Stream data, IOdinContext odinContext)
    {
        await QuotaGuard.AssertCanAddPayloadBytesAsync();

        if (Package.Payloads.Any(p => p.KeyEquals(key)))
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
            throw new OdinSystemException(
                $"Failed to write all expected data in stream. Wrote {bytesWritten} but should have been {data.Length}");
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
            throw new OdinSystemException(
                $"Failed to write all expected data in stream. Wrote {bytesWritten} but should have been {data.Length}");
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

    public async Task<FileUpdateResult> FinalizeFileUpdate(IOdinContext odinContext)
    {
        var (keyHeader, metadata, serverMetadata) = await UnpackMetadata(Package, odinContext);

        await this.ValidateUploadCore(Package, keyHeader, metadata, serverMetadata, odinContext);

        if (Package.InstructionSet.Locale == UpdateLocale.Local)
        {
            if (metadata.VersionTag == null)
            {
                throw new OdinClientException("Missing version tag for update operation", OdinClientErrorCode.MissingVersionTag);
            }

            var uploadedPayloads = await ProcessExistingFileUploadAsync(Package, keyHeader, metadata, serverMetadata, odinContext);

            var existingHeader = await FileSystem.Storage.GetServerFileHeader(Package.InternalFile, odinContext);

            var recipientStatus = await ProcessTransitInstructions(Package, Package.PeerTarget, keyHeader, metadata.IsEncrypted, odinContext);

            return new FileUpdateResult
            {
                File = new ExternalFileIdentifier()
                {
                    FileId = metadata.File.FileId,
                    TargetDrive = Package.InstructionSet.File.TargetDrive
                },
                GlobalTransitId = metadata.GlobalTransitId,
                NewVersionTag = metadata.VersionTag.GetValueOrDefault(),
                Updated = DriveStorageServiceBase.UpdatedAfterOwnWrites(Package.InternalFile, existingHeader.FileMetadata.Updated, odinContext),
                // From what this write stored, as NewVersionTag is: a write landing since would make the header's a mismatch
                VersionUpdated = DriveFileUtility.VersionUpdatedIfAnswered(metadata, odinContext),
                RecipientStatus = recipientStatus,
                Payloads = (uploadedPayloads ?? []).Select(PayloadUploadReceipt.From).ToList()
            };
        }

        if (Package.InstructionSet.Locale == UpdateLocale.Peer)
        {
            // Note: all changes on remote servers need to use the Package.NewVersionTag
            // There is no local file - everything would be on the temp-transient-drive

            // We send a version tag to other identities so that we can also return it to
            // the local caller since currently, there is no method to get back info from
            // the outbox when sending transient files.

            if (!serverMetadata.AllowDistribution)
            {
                throw new OdinClientException("AllowDistribution must be true when UpdateLocale is Peer");
            }

            // The recipient's copy's, as the client named it, before the transient file takes a version tag of its own
            // (docs/file-access.md, "Changing a file you sent")
            var expectedVersionTag = metadata.VersionTag;

            await FileSystem.Storage.CommitNewFile(Package.InternalFile, keyHeader, metadata, serverMetadata, false,
                odinContext, sourceArea: StagingArea.Upload);

            var recipientStatus = await _peerOutgoingTransferService.SendFromTransientDriveAsync(Package.InternalFile, FileSystem,
                () => ProcessTransitInstructions(Package, Package.PeerTarget, keyHeader, metadata.IsEncrypted, odinContext, expectedVersionTag),
                odinContext);

            return new FileUpdateResult()
            {
                File = new ExternalFileIdentifier()
                {
                    FileId = Guid.Empty,
                    TargetDrive = new TargetDrive()
                    {
                        Alias = GuidId.Empty,
                        Type = GuidId.Empty
                    }
                },
                GlobalTransitId = metadata.GlobalTransitId,
                NewVersionTag = Package.NewVersionTag,
                // Note: no local header exists for peer updates; these are the descriptors sent to recipients
                Payloads = (metadata.Payloads ?? []).Select(PayloadUploadReceipt.From).ToList(),
                RecipientStatus = recipientStatus
            };
        }

        throw new NotImplementedException($"Unhandled UpdateLocale: {Package.InstructionSet.Locale}");
    }

    /// <summary>
    /// Validates the uploaded data is correct before mapping to its final form.
    /// </summary>
    /// <param name="updateDescriptor"></param>
    /// <returns></returns>
    protected abstract Task ValidateUploadDescriptor(UpdateFileDescriptor updateDescriptor);

    /// <summary>
    /// Called when then uploaded file exists on disk.  This is called after core validations are complete.
    /// Returns the payload descriptors written to the file header by this update (append/overwrite operations).
    /// </summary>
    protected virtual async Task<List<PayloadDescriptor>> ProcessExistingFileUploadAsync(FileUpdatePackage package, KeyHeader keyHeader,
        FileMetadata metadata,
        ServerMetadata serverMetadata,
        IOdinContext odinContext)
    {
        var manifest = new BatchUpdateManifest()
        {
            NewVersionTag = Package.NewVersionTag,
            PayloadInstruction = package.InstructionSet.Manifest.PayloadDescriptors?.Select(p => new PayloadInstruction()
            {
                Key = p.PayloadKey,
                OperationType = p.PayloadUpdateOperationType
            }).ToList(),

            KeyHeader = keyHeader,
            FileMetadata = metadata,
            ServerMetadata = serverMetadata
        };

        // TODO what if success is false?
        var (success, payloads) = await FileSystem.Storage.UpdateBatchAsync(package.InternalFile, package.InternalFile,
            manifest, odinContext, null, sourceArea: StagingArea.Upload);

        if (success == false)
            throw new OdinClientException("No, I couldn't do it, success is false");

        return payloads;
    }

    /// <summary>
    /// Maps the uploaded file to the <see cref="FileMetadata"/> which will be stored on disk,
    /// </summary>
    /// <returns></returns>
    protected abstract Task<FileMetadata> MapUploadToMetadata(FileUpdatePackage package, UpdateFileDescriptor updateDescriptor,
        IOdinContext odinContext);

    protected virtual async Task<(KeyHeader keyHeader, FileMetadata metadata, ServerMetadata serverMetadata)> UnpackMetadata(
        FileUpdatePackage package,
        IOdinContext odinContext)
    {
        var clientSharedSecret = odinContext.PermissionsContext.SharedSecretKey;

        var decryptedJsonBytes = AesCbc.Decrypt(package.Metadata, clientSharedSecret, package.InstructionSet.TransferIv);
        var updateDescriptor = OdinSystemSerializer.Deserialize<UpdateFileDescriptor>(decryptedJsonBytes.ToStringFromUtf8Bytes());

        KeyHeader keyHeader = updateDescriptor.FileMetadata.IsEncrypted
            ? await ZkDriveFiles.OpenForWriteAsync(updateDescriptor.EncryptedKeyHeader, package.InternalFile.DriveId,
                FileSystem.Storage.GetFileSystemType(), _driveManager, odinContext)
            : KeyHeader.Empty();

        await ValidateUploadDescriptor(updateDescriptor);

        var metadata = await MapUploadToMetadata(package, updateDescriptor, odinContext);
        metadata.Validate(odinContext.Tenant);

        var serverMetadata = new ServerMetadata()
        {
            AccessControlList = updateDescriptor.FileMetadata.AccessControlList,
            AllowDistribution = updateDescriptor.FileMetadata.AllowDistribution
        };

        return (keyHeader, metadata, serverMetadata);
    }

    protected virtual async Task<Dictionary<string, TransferStatus>> ProcessTransitInstructions(FileUpdatePackage package,
        FileIdentifier targetFile,
        KeyHeader keyHeader,
        bool isEncrypted,
        IOdinContext odinContext,
        Guid? expectedVersionTag = null)
    {
        Dictionary<string, TransferStatus> recipientStatus = null;
        var recipients = package.InstructionSet.Recipients;

        if (recipients?.Any() ?? false)
        {
            targetFile.AssertIsValidPeerTarget();

            recipientStatus = await _peerOutgoingTransferService.UpdateFile(
                package.InternalFile,
                keyHeader,
                targetFile,
                package.InstructionSet.Manifest,
                package.InstructionSet.Recipients,
                package.NewVersionTag,
                package.FileSystemType,
                package.InstructionSet.UseAppNotification ? package.InstructionSet.AppNotificationOptions : null,
                package.InstructionSet.Locale,
                odinContext,
                overrideDataSource: null,
                expectedVersionTag: expectedVersionTag,
                sealedFor: package.InstructionSet.RecipientKeyHeaders,
                isEncrypted: isEncrypted);
        }

        return recipientStatus;
    }

    /// <summary>
    /// Validates rules that apply to all files; regardless of being comment, standard, or some other type we've not yet conceived
    /// </summary>
    private async Task ValidateUploadCore(FileUpdatePackage package, KeyHeader keyHeader, FileMetadata metadata,
        ServerMetadata serverMetadata, IOdinContext odinContext)
    {
        //re-run validation in case we need to verify the instructions are good for encrypted data
        Package.InstructionSet.AssertIsValid(metadata.IsEncrypted);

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
                throw new OdinClientException("When the file is encrypted, you must specify a valid payload IV of 16 bytes",
                    OdinClientErrorCode.InvalidUpload);
            }
        }

        var drive = await _driveManager.GetDriveAsync(package.InternalFile.DriveId, true);
        SelectiveShareDrives.AssertAclFitsDrive(drive, serverMetadata.AccessControlList);

        // The final descriptors: uploaded payloads, or the manifest's when the payloads are remote
        PayloadHash.AssertValid(metadata.Payloads, metadata.IsEncrypted);

        // An update sent to peers only is staged on the transient drive, which says that nothing of it stays
        ZkDriveFiles.AssertMayBeSent(drive, FileSystem.Storage.GetFileSystemType(), metadata.IsEncrypted, keyHeader.Iv,
            package.InstructionSet.Recipients, package.InstructionSet.RecipientKeyHeaders, isTransient: false, odinContext);

        if (package.InstructionSet.Locale == UpdateLocale.Local)
        {
            await PayloadHash.AssertIvsRotatedAsync(package.Payloads, metadata.IsEncrypted,
                () => FileSystem.Storage.GetServerFileHeader(package.InternalFile, odinContext, confirmAMiss: true));
        }

        if (metadata.AppData.UniqueId.HasValue)
        {
            if (metadata.AppData.UniqueId.Value == Guid.Empty)
            {
                throw new OdinClientException("UniqueId cannot be an empty Guid (all zeros)", OdinClientErrorCode.MalformedMetadata);
            }
        }

        // A zero-knowledge drive's key header was checked unopened (EncryptedKeyHeader.AssertValidZkDrive)
        if (metadata.IsEncrypted && keyHeader is not ClientLockedKeyHeader)
        {
            if (ByteArrayUtil.IsStrongKey(keyHeader.Iv) == false ||
                ByteArrayUtil.IsStrongKey(keyHeader.AesKey.GetKey()) == false)
            {
                throw new OdinClientException(
                    $"The encryption key is too simple: IV [{Utilities.BytesToHexString(keyHeader.Iv)}], the AesKey is {keyHeader.AesKey.GetKey().Length} long.",
                    code: OdinClientErrorCode.InvalidKeyHeader);
            }
        }

        metadata.Validate(odinContext.Tenant);
    }

    public async Task CleanupStagingFiles(IOdinContext odinContext)
    {
        if (Package?.Payloads?.Any() ?? false)
        {
            await FileSystem.Storage.CleanupUploadTemporaryFiles(
                Package.InternalFile,
                Package.GetFinalPayloadDescriptors(),
                odinContext);
        }
    }
}