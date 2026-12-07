using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Odin.Core;
using Odin.Core.Time;
using Odin.Services.Apps;
using Odin.Core.Exceptions;
using Odin.Services.Authorization.Apps;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Drives.Management;

namespace Odin.Services.Peer.Incoming.Drive.Query
{
    public class PeerDriveQueryService(
        IDriveManager driveManager,
        IDriveFileSystem fileSystem,
        IAppRegistrationService appRegistrationService)
    {
        public async Task<QueryModifiedResult> QueryModified(FileQueryParamsV1 qp, QueryModifiedResultOptions options,
            IOdinContext odinContext)
        {
            var results = await fileSystem.Query.GetModified(qp.DriveId, qp, options, odinContext);
            return results;
        }

        public async Task<QueryBatchCollectionResponse> QueryBatchCollection(QueryBatchCollectionRequest request, IOdinContext odinContext)
        {
            var results = await fileSystem.Query.GetBatchCollection(request.Queries, odinContext);
            return results;
        }

        public async Task<QueryBatchResult> QueryBatch(FileQueryParamsV1 qp, QueryBatchResultOptions options, IOdinContext odinContext)
        {
            var results = await fileSystem.Query.GetBatch(qp.DriveId, qp, options, odinContext);
            return results;
        }

        public async Task<SharedSecretEncryptedFileHeader> GetFileHeader(TargetDrive targetDrive, Guid fileId, IOdinContext odinContext)
        {
            var file = new InternalDriveFileId()
            {
                DriveId = targetDrive.Alias,
                FileId = fileId
            };

            var result = await fileSystem.Storage.GetSharedSecretEncryptedHeader(file, odinContext);

            return result;
        }

        public async Task<(
                string encryptedKeyHeader64,
                bool IsEncrypted,
                PayloadDescriptor payloadDescriptor,
                PayloadStream ps)>
            GetPayloadStreamAsync(
                TargetDrive targetDrive,
                Guid fileId,
                string key,
                FileChunk chunk,
                IOdinContext odinContext)
        {
            var file = new InternalDriveFileId()
            {
                DriveId = targetDrive.Alias,
                FileId = fileId
            };

            var (header, payloadDescriptor, encryptedKeyHeaderForPayload, fileExists) =
                await fileSystem.Storage.GetPayloadSharedSecretEncryptedKeyHeaderAsync(file, key, odinContext);

            if (!fileExists)
            {
                return (null, default, null, null);
            }

            string encryptedKeyHeader64 = encryptedKeyHeaderForPayload?.ToBase64();

            // NOTE: caller takes ownership of ps and is responsible for disposing
            var ps = await fileSystem.Storage.GetPayloadStreamAsync(file, key, chunk, odinContext);

            return (encryptedKeyHeader64, header.FileMetadata.IsEncrypted, payloadDescriptor, ps);
        }

        public async Task<(string encryptedKeyHeader64,
                bool IsEncrypted,
                PayloadDescriptor descriptor,
                string ContentType,
                UnixTimeUtc LastModified,
                Stream thumb)>
            GetThumbnailAsync(TargetDrive targetDrive, Guid fileId, int height, int width, string payloadKey, IOdinContext odinContext)
        {
            var file = new InternalDriveFileId()
            {
                DriveId = targetDrive.Alias,
                FileId = fileId
            };

            var (header, payloadDescriptor, encryptedKeyHeaderForPayload, fileExists) =
                await fileSystem.Storage.GetPayloadSharedSecretEncryptedKeyHeaderAsync(file, payloadKey, odinContext);

            if (!fileExists)
            {
                return (null, default, null, null, default, null);
            }

            var thumbs = payloadDescriptor.Thumbnails?.ToList();
            var thumbnail = DriveFileUtility.FindMatchingThumbnail(thumbs, width, height, directMatchOnly: false);
            if (null == thumbnail)
            {
                return (null, default, null, null, default, null);
            }

            var (thumb, _) =
                await fileSystem.Storage.GetThumbnailPayloadStreamAsync(file, width, height, payloadKey, payloadDescriptor.Uid, odinContext);
            string encryptedKeyHeader64 = encryptedKeyHeaderForPayload?.ToBase64();
            return (encryptedKeyHeader64, header.FileMetadata.IsEncrypted, payloadDescriptor, thumbnail.ContentType,
                payloadDescriptor.LastModified, thumb);
        }

        /// <summary>
        /// What <c>/apps/{appSlug}/drives/{driveSlug}</c> names here, so a remote caller can address a
        /// drive without both sides sharing hardcoded guid constants.  Null when nothing answers to
        /// that address, and equally when the caller may not read it.
        /// </summary>
        /// <remarks>
        /// Any grant on the drive is enough -- read, write, or conditional-temporal-read.  Guarding on
        /// Read alone would lock out the two callers this address most exists for: the deposit-only
        /// writer, whose GrantOn=Connect circle grants Write and no read
        /// (docs/connection-defaults.md), and the temporal reader, whose grant is neither.  Both could
        /// act on the drive but never learn its address.  Holding any grant already proves the caller
        /// legitimately knows of the drive, so this reveals nothing a drive-type query does not.
        ///
        /// Not-found and not-permitted return the same null, so this gives a caller without a grant nothing.  Which
        /// apps and drives exist is not hidden by it: a drive's public key is served to any identity
        /// (<see cref="GetDriveWriteOnlyPublicKeyAsync"/>), a 404 when there is no such drive.
        /// </remarks>
        public async Task<PerimeterDriveData> ResolveDriveAddressAsync(OdinSlug appSlug, OdinSlug driveSlug,
            IOdinContext odinContext)
        {
            var app = await appRegistrationService.GetAppRegistrationBySlugAsync(appSlug, odinContext);
            if (app == null)
            {
                return null;
            }

            var drive = await driveManager.GetDriveBySlugAsync(app.AppId, driveSlug, odinContext);
            if (drive == null)
            {
                return null;
            }

            var perms = odinContext.PermissionsContext;
            var canSee = perms.HasDrivePermission(drive.Id, DrivePermission.Read) ||
                         perms.HasDrivePermission(drive.Id, DrivePermission.Write) ||
                         perms.HasDrivePermission(drive.Id, DrivePermission.ConditionalTemporalRead);

            if (!canSee)
            {
                return null;
            }

            return new PerimeterDriveData
            {
                TargetDrive = drive.TargetDriveInfo,
                Attributes = drive.Attributes
            };
        }

        /// <summary>
        /// Serves a drive's write-only public key, so a caller can seal a deposit to a drive it may
        /// write but never read, or seal a key for this identity to open (a Selective Share circle key).
        /// </summary>
        /// <remarks>
        /// <b>To any identity, on every drive.</b>  The key is public, and sealing to it puts nothing on the
        /// drive: a deposit still needs Write, checked when it arrives, which the answer says the caller holds.  The
        /// answer says the drive exists, and whether it is zero knowledge and how it is shared; a missing drive is a 404.
        /// <para>
        /// Every drive is minted a keypair at creation and the migration backfills the rest, so a
        /// null here is a drive that predates both and escaped the upgrade -- a server-side fault,
        /// not something the caller can act on.
        /// </para>
        /// </remarks>
        public async Task<DrivePublicKeyResponse> GetDriveWriteOnlyPublicKeyAsync(OdinSlug appSlug, OdinSlug driveSlug,
            IOdinContext odinContext)
        {
            var app = await appRegistrationService.GetAppRegistrationBySlugAsync(appSlug, odinContext);
            if (app == null)
            {
                return null;
            }

            var drive = await driveManager.GetDriveBySlugAsync(app.AppId, driveSlug, odinContext);
            if (drive == null)
            {
                return null;
            }

            if (drive.WriteOnlyKeyPair == null)
            {
                throw new OdinSystemException(
                    $"Drive {drive.Id} has no write-only keypair; it cannot collect deposits");
            }

            return new DrivePublicKeyResponse
            {
                PublicKeyJwk = drive.WriteOnlyKeyPair.PublicKeyJwk(),
                PublicKeyCrc32 = drive.WriteOnlyKeyPair.crc32c,
                IsZeroKnowledge = drive.IsZeroKnowledge,
                SharingModel = drive.SharingModel,
                CallerMayWrite = await fileSystem.Storage.CanWriteToDrive(drive.Id, odinContext)
            };
        }

        /// <summary>
        /// The drives <paramref name="appId"/> owns here that the caller may read; a follower's feed sync asks for the
        /// feed app's, its channels.
        /// </summary>
        public async Task<IEnumerable<PerimeterDriveData>> GetDrivesByAppAsync(Guid appId, IOdinContext odinContext)
        {
            var drives = await driveManager.GetDrivesByAppIdAsync(appId, odinContext);
            var perms = odinContext.PermissionsContext;
            return drives.Where(drive => perms.HasDrivePermission(drive.Id, DrivePermission.Read))
                .Select(drive => new PerimeterDriveData()
                {
                    TargetDrive = drive.TargetDriveInfo,
                    Attributes = drive.Attributes
                });
        }

        public async Task<IEnumerable<PerimeterDriveData>> GetDrivesAsync(Guid driveType, IOdinContext odinContext)
        {
            //filter drives by only returning those the caller can see
            var allDrives = await driveManager.GetDrivesAsync(driveType, PageOptions.All, odinContext);
            var perms = odinContext.PermissionsContext;
            var readableDrives = allDrives.Results.Where(drive => perms.HasDrivePermission(drive.Id, DrivePermission.Read));
            return readableDrives.Select(drive => new PerimeterDriveData()
            {
                TargetDrive = drive.TargetDriveInfo,
                Attributes = drive.Attributes
            });
        }
    }
}