using System.Collections.Generic;
using System.Text.Json.Serialization;
using Odin.Services.Drives.Shares;
using System;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Storage;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Peer.Encryption;

namespace Odin.Services.Apps
{
    public class SharedSecretEncryptedFileHeader
    {
        public Guid FileId { get; set; }

        public TargetDrive TargetDrive { get; set; }

        public Guid DriveId => this.TargetDrive.Alias;

        public FileState FileState { get; set; }

        public FileSystemType FileSystemType { get; set; }

        public EncryptedKeyHeader SharedSecretEncryptedKeyHeader { get; set; }

        /// <summary>
        /// For a caller reading an encrypted file through a share, whose key header is always the share's
        /// (<see cref="EncryptionType.Share"/>): whether the stored one is still sealed, a deposit no owner device has
        /// locked with the drive's key yet.  It says which key header a member's update sends: a new sealed one when
        /// true, the share's (the file's key kept) when false (<see cref="ZkDriveFiles.KeepFileKey"/>).  As of the read: an
        /// owner device's lock keeps the version tag and changes nothing a member watches, so read it just before an
        /// update.  Locked in between, another member's sealed update is refused and a read again answers; its
        /// depositor's lands and leaves it sealed, for a key holder to lock again (<see cref="ZkDriveFiles.AssertMayReplace"/>).  Not written
        /// for a comment, whose key header is its file's key (<see cref="EncryptionType.FileKey"/>), nor for any other
        /// caller, who gets the stored key header itself.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? StoredKeyHeaderSealed { get; set; }

        public ClientFileMetadata FileMetadata { get; set; }

        public ServerMetadata ServerMetadata { get; set; }

        public int Priority { get; set; }

        public Int64 FileByteCount { get; set; }

        /// <summary>
        /// On a Selective Share drive, the file's live shares, when an owner caller asked for them (<c>includeShares</c>,
        /// docs/selective-share-pr3-plan.md, section 5); not written when not asked.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ShareRow> Shares { get; set; }

        public void AssertFileIsActive()
        {
            if (this.FileState == FileState.Deleted)
            {
                throw new OdinSecurityException($"File is deleted.");
            }
        }

        public void AssertOriginalAuthor(OdinId odinId)
        {
            if (string.IsNullOrEmpty(this.FileMetadata.OriginalAuthor))
            {
                // backwards compatibility
                AssertOriginalSender(odinId);
            }

            if (this.FileMetadata.OriginalAuthor != odinId)
            {
                throw new OdinSecurityException("Sender does not match original author");
            }
        }

        public bool IsOriginalAuthor(OdinId odinId)
        {
            return this.FileMetadata.OriginalAuthor == odinId;
        }

        public void AssertOriginalSender(OdinId odinId)
        {
            if (string.IsNullOrEmpty(this.FileMetadata.SenderOdinId))
            {
                throw new OdinSecurityException(
                    $"Original file does not have a sender (FileId: {this.FileId} on Drive: {this.TargetDrive})");
            }

            if (!IsOriginalSender(this.FileMetadata.SenderOdinId, odinId))
            {
                throw new OdinSecurityException("Sender does not match original sender");
            }
        }

        /// <summary>Whether <paramref name="odinId"/> sent the stored file, whose sender is <paramref name="storedSender"/>.</summary>
        public static bool IsOriginalSender(string storedSender, OdinId odinId) =>
            !string.IsNullOrEmpty(storedSender) && new OdinId(storedSender) == odinId;
    }
}