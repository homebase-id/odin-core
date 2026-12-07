using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Time;
using Odin.Core.Util;

namespace Odin.Services.Drives.DriveCore.Storage
{
    public enum FileState
    {
        Deleted = 0,
        Active = 1,
        // Archived = 3
    }

    /// <summary>
    /// Metadata about the file being stored.  This data is managed by the system. See AppFileMetaData for
    /// data owned by the app
    /// </summary>
    public class FileMetadata
    {
        public static readonly int MaxPayloadsCount = 25;

        public FileMetadata()
        {
            this.File = new InternalDriveFileId()
            {
                DriveId = Guid.Empty,
                FileId = Guid.Empty
            };

            this.AppData = new AppFileMetaData();
            this.Payloads = new List<PayloadDescriptor>();
        }

        public FileMetadata(InternalDriveFileId file)
        {
            this.File = file;
            this.AppData = new AppFileMetaData();
        }

        /// <summary>
        /// A file to which this file references.  I.e. this file is a comment about another file
        /// </summary>
        public GlobalTransitIdFileIdentifier ReferencedFile { get; set; }

        public InternalDriveFileId File { get; set; }

        /// <summary>
        /// A globally unique Id to cross reference this file across Identities 
        /// </summary>
        public Guid? GlobalTransitId { get; set; }

        public FileState FileState { get; set; }

        private UnixTimeUtc _created;

        public UnixTimeUtc Created
        {
            get => _created;
            init => _created = value;
        }

        private UnixTimeUtc _updated;

        public UnixTimeUtc Updated
        {
            get => _updated;
            init => _updated = value;
        }

        private UnixTimeUtc _versionTagModified;

        /// <summary>
        /// When the file got its <see cref="VersionTag"/>: the <see cref="Updated"/> of the write that gave it the tag.
        /// Writes that keep the tag (reactions, transfer history, local app data, shares) move <see cref="Updated"/> alone.
        /// The database sets it when the header is saved, whatever a peer's copy of this object carried.
        /// </summary>
        public UnixTimeUtc VersionTagModified
        {
            get => _versionTagModified;
            init => _versionTagModified = value;
        }

        public UnixTimeUtc TransitCreated { get; set; }

        /// <summary>
        /// When the file was last changed over transit by a peer, whoever the peer: a sender's send again, a peer's update
        /// (a member's edit included) or a followed identity's change of a feed item.  0 for a file never changed that way,
        /// a new file included.  The storage layer sets it, and only for a write whose caller says it is a peer's change
        /// (changedByPeer); every other write keeps it, the owner's, its apps' and the system's.  On the feed drive a push
        /// or a catch-up sync counts only when it changes the post itself, not for a reaction or a sync that brings nothing
        /// new (FeedWriter) (#2065)
        /// </summary>
        public UnixTimeUtc TransitUpdated { get; set; }

        public ReactionSummary ReactionPreview { get; set; }

        /// <summary>
        /// If true, the payload is encrypted by the client.  In reality, you SHOULD to encrypt all
        /// data yet there are use cases where we need anonymous users to read data (i.e. some profile attributes, etc.)
        /// </summary>
        public bool IsEncrypted { get; set; }

        /// <summary>
        /// The OdinId of the DI that sent this file.  This might vary from the <see cref="OriginalAuthor"/>
        /// </summary>
        public string SenderOdinId { get; set; }

        /// <summary>
        /// The first identity which created this file.
        /// </summary>
        public OdinId? OriginalAuthor { get; set; }

        public AppFileMetaData AppData { get; set; }

        /// <summary>
        /// The owner's own data about the file; it never leaves the identity.  It is stored in a column of its own, so this
        /// object's JSON is only ever what crosses to a peer (a transfer, a feed push, an inbox row): leaving it out of the
        /// JSON keeps every sender from sending it and every receiver from taking one an older sender still sends (#2187).
        /// The owner's clients get it through <see cref="Odin.Services.Apps.ClientFileMetadata"/>.
        /// </summary>
        [JsonIgnore]
        public LocalAppMetadata LocalAppData { get; set; }

        public List<PayloadDescriptor> Payloads { get; set; }

        public Guid? VersionTag { get; set; }

        /// <summary>
        /// When this header is set, this header is a copy of the original found at the source. 
        /// </summary>
        public DataSource DataSource { get; set; }

        /// <summary>
        /// When this file expires, in milliseconds. <c>0</c> never, <c>&gt; 0</c> an absolute
        /// <see cref="UnixTimeUtc"/>, <c>&lt; 0</c> a duration measured from the first payload read.
        /// See <see cref="FileTtl"/>.
        ///
        /// It lives here rather than on ServerMetadata because it must cross peer: PeerFileWriter
        /// deserializes this whole object from the transfer, while it builds a fresh ServerMetadata on
        /// receipt. That is what lets every member of a group expire their own copy of a message.
        /// </summary>
        public long Ttl { get; set; }

        /// <param name="databaseVersionTagModified">When the row got its version tag, from a write that gave it one</param>
        public void SetCreatedModifiedWithDatabaseValue(UnixTimeUtc databaseCreated, UnixTimeUtc? databaseModified,
            UnixTimeUtc? databaseVersionTagModified = null)
        {
            _created = databaseCreated;
            if (databaseVersionTagModified != null)
                _versionTagModified = databaseVersionTagModified.Value;

            if (databaseModified != null)
                _updated = databaseModified.Value;
            else
                _updated = UnixTimeUtc.ZeroTime;
        }


        // The record is needed to fill in specific colums from the record that are not in the Dto,
        // i.e. the columns that are commented out above
        public FileMetadata(FileMetadataDto fileMetadataDto, DriveMainIndexRecord record)
        {
            // First fill in the data from the DTO object
            //
            ReferencedFile = fileMetadataDto.ReferencedFile;
            // File = fileMetadataDto.File;
            // GlobalTransitId = fileMetadataDto.GlobalTransitId;
            // FileState = fileMetadataDto.FileState;
            // Created = fileMetadataDto.Created;
            // Updated = fileMetadataDto.Updated;
            TransitCreated = fileMetadataDto.TransitCreated;
            TransitUpdated = fileMetadataDto.TransitUpdated;
            // ReactionPreview = ReactionPreview,
            IsEncrypted = fileMetadataDto.IsEncrypted;
            // SenderOdinId = fileMetadataDto.SenderOdinId;
            OriginalAuthor = fileMetadataDto.OriginalAuthor;
            // AppData = AppData,
            // LocalAppData = fileMetadataDto.LocalAppData;
            Payloads = fileMetadataDto.Payloads;
            // VersionTag = VersionTag,

            DataSource = fileMetadataDto.DataSource;
            Ttl = fileMetadataDto.Ttl;

            // SANITY CHECK:
            // There are EIGHT fields in the DTO.
            // There are EIGHTEEN properties in the FileMetaData
            // There must be TEN assignments below

            // Now fill in FileMetadata with column specific values from the record
            //

            File = new InternalDriveFileId() { FileId = record.fileId, DriveId = record.driveId };
            GlobalTransitId = record.globalTransitId;
            FileState = (FileState)record.fileState;
            Created = record.created;
            Updated = record.modified;
            VersionTagModified = record.versionTagModified;

            ReactionPreview = string.IsNullOrEmpty(record.hdrReactionSummary)
                ? null
                : OdinSystemSerializer.Deserialize<ReactionSummary>(record.hdrReactionSummary);
            SenderOdinId = record.senderId;
            AppData = OdinSystemSerializer.Deserialize<AppFileMetaData>(record.hdrAppData);
            LocalAppData = string.IsNullOrEmpty(record.hdrLocalAppData)
                ? null
                : OdinSystemSerializer.Deserialize<LocalAppMetadata>(record.hdrLocalAppData);

            if (LocalAppData != null)
            {
                LocalAppData.VersionTag = record.hdrLocalVersionTag.GetValueOrDefault();
            }

            VersionTag = record.hdrVersionTag;
        }

        public PayloadDescriptor GetPayloadDescriptor(string key, bool failIfNotFound = false, string failureMessage = null)
        {
            var descriptor = Payloads?.SingleOrDefault(pk => pk.KeyEquals(key));
            if (null == descriptor && failIfNotFound)
            {
                throw new OdinClientException(failureMessage ?? $"Could not find payload with key [{key}]",
                    OdinClientErrorCode.InvalidPayload);
            }

            return descriptor;
        }

        public bool PayloadsAreRemote => DataSource?.PayloadsAreRemote ?? false;

        public bool TryValidate(OdinId tenant, out OdinClientException exception)
        {
            try
            {
                Validate(tenant);
                exception = null;
                return true;
            }
            catch (OdinClientException oce)
            {
                exception = oce;
                return false;
            }
        }

        public void Validate(OdinId tenant)
        {
            File.Validate();
            ReactionPreview?.Validate();

            if (!string.IsNullOrEmpty(SenderOdinId))
            {
                AsciiDomainNameValidator.AssertValidDomain(SenderOdinId); // Because senderOdinId is a string and not an OdinId...
            }

            AppData?.Validate();
            LocalAppData?.Validate();
            DataSource?.Validate();

            if (DataSource != null)
            {
                DataSource.Validate();

                if (DataSource.DriveId == this.File.DriveId && DataSource.Identity == tenant)
                {
                    throw new OdinClientException("DataSource DriveId must be different than the drive for this file");
                }

                if (DataSource.PayloadsAreRemote)
                {
                    if (!Payloads?.Any() ?? false)
                    {
                        // throw new OdinClientException("Payload Descriptors are required when DataSource.PayloadsAreRemote is true");
                    }
                }
            }

            if (!PayloadsAreRemote)
            {
                if ((Payloads?.Count ?? 0) > MaxPayloadsCount)
                {
                    throw new OdinClientException($"Too many Payloads count {Payloads?.Count ?? 0} in FileMetadata max {MaxPayloadsCount}");
                }

                foreach (var payload in Payloads ?? [])
                {
                    payload.Validate();
                }
            }
        }
    }
}