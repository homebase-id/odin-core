using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using NodaTime;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Storage;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Time;
using Odin.Services.Apps;
using Odin.Services.Authorization.Acl;
using Odin.Services.Base;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.Shares;
using Odin.Services.Mediator;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Incoming.Drive.Transfer;
using Odin.Services.Util;

namespace Odin.Services.Drives.FileSystem.Base;

public static class DriveFileUtility
{
    //public const string ValidPayloadKeyRegex = @"^[a-z0-9_]{8,10}$";

    // public const int MaxAppDataContentLength = 10 * 1024; MOVED TO AppMetaData.MaxAppDataContentLength
    // public const int MaxLocalAppDataContentLength = 4 * 1024; MOVED TO LocalAppMetaData.MaxLocalAppDataContentLength
    // public const int MaxTinyThumbLength = 1 * 1024;  MOVED TO ThumbNailContent.MaxTinyThumbLength


    /// <summary>
    /// A stored aes key header, opened with the drive's storage key the caller holds; the copy of the storage
    /// key is wiped.  Not for a client-locked one, which the server can't open (<see cref="ZkDriveFiles.IsClientLocked"/>).
    /// </summary>
    public static KeyHeader OpenWithStorageKey(ServerFileHeader header, IOdinContext odinContext)
    {
        var storageKey = odinContext.PermissionsContext.GetDriveStorageKey(header.FileMetadata.File.DriveId);
        try
        {
            return header.EncryptedKeyHeader.DecryptAesToKeyHeader(ref storageKey);
        }
        finally
        {
            storageKey.Wipe();
        }
    }

    /// <summary>
    /// Converts the ServerFileHeader to a SharedSecretEncryptedHeader
    /// </summary>
    /// <param name="callerShares">On a Selective Share drive, an outside caller's live shares (<see cref="CallerShares.LiveRowsOf"/>),
    /// the one the read rule let them in through first: the header comes with them, and an encrypted file's key header is
    /// that first share's locked file key with the file's IV (docs/selective-share-pr3-plan.md, section 6), never the
    /// file's own.  For a comment, the shares of the file it comments on: its key header is that file's locked file key
    /// with the comment's own IV (section 10).</param>
    /// <param name="drive">The file's drive, for the read rule's backstop (<see cref="ZkDriveFiles.VisibleTo"/>).</param>
    public static SharedSecretEncryptedFileHeader CreateClientFileHeader(ServerFileHeader header, StorageDrive drive,
        IOdinContext odinContext, bool forceIncludeServerMetadata = false, IReadOnlyList<DriveAclIndexRecord> callerShares = null)
    {
        if (header == null)
        {
            return null;
        }

        var callerShare = callerShares?.FirstOrDefault();

        EncryptedKeyHeader sharedSecretEncryptedKeyHeader;
        if (callerShare != null)
        {
            sharedSecretEncryptedKeyHeader = header.FileMetadata.IsEncrypted
                ? EncryptedKeyHeader.ForShare(header.EncryptedKeyHeader.Iv, callerShare.lockedFileKey)
                : EncryptedKeyHeader.Empty();
        }
        else if (ZkDriveFiles.IsClientLocked(header))
        {
            // A backstop: the read rule (IDriveAclAuthorizationService.CallerMayReadAsync) has already left out a file this
            // refuses
            ZkDriveFiles.AssertVisibleTo(drive, header, odinContext);

            // Returned as stored, sealed or zkDrive: only a device holding the drive's keys opens it.  But a Server Share
            // deposit's tombstone has no content for its sealed key header to open, so it goes out empty, as any tombstone the
            // server locked does
            sharedSecretEncryptedKeyHeader = header.FileMetadata.FileState == FileState.Deleted && drive?.ServerOpensDeposits == true
                ? EncryptedKeyHeader.Empty()
                : header.EncryptedKeyHeader;
        }
        else if (header.FileMetadata.IsEncrypted)
        {
            var keyHeader = OpenWithStorageKey(header, odinContext);
            var clientSharedSecret = odinContext.PermissionsContext.SharedSecretKey;
            sharedSecretEncryptedKeyHeader =
                EncryptedKeyHeader.EncryptKeyHeaderAes(keyHeader, header.EncryptedKeyHeader.Iv, ref clientSharedSecret);
        }
        else
        {
            sharedSecretEncryptedKeyHeader = EncryptedKeyHeader.Empty();
        }

        int priority = 1000;

        //TODO: this a strange place to calculate priority yet it was the best place w/o having to send back the acl outside of this method
        switch (header.ServerMetadata.AccessControlList.RequiredSecurityGroup)
        {
            case SecurityGroupType.Anonymous:
                priority = 500;
                break;
            case SecurityGroupType.Authenticated:
                priority = 400;
                break;
            case SecurityGroupType.Connected:
                priority = 300;
                break;
            case SecurityGroupType.Owner:
                priority = 1;
                break;
        }

        var clientFileHeader = new SharedSecretEncryptedFileHeader()
        {
            FileId = header.FileMetadata.File.FileId,
            TargetDrive = odinContext.PermissionsContext.GetTargetDrive(header.FileMetadata.File.DriveId),
            FileState = header.FileMetadata.FileState,
            FileSystemType = header.ServerMetadata.FileSystemType,
            SharedSecretEncryptedKeyHeader = sharedSecretEncryptedKeyHeader,
            StoredKeyHeaderSealed = callerShare != null && header.FileMetadata.IsEncrypted &&
                                    header.ServerMetadata.FileSystemType == FileSystemType.Standard
                ? Deposits.IsDeposit(header)
                : null,
            FileMetadata = RedactFileMetadata(header.FileMetadata, odinContext),
            Priority = priority,
            FileByteCount = header.ServerMetadata.FileByteCount,
        };

        //add additional info
        if (odinContext.Caller.IsOwner || forceIncludeServerMetadata)
        {
            clientFileHeader.ServerMetadata = header.ServerMetadata;
        }

        // The member sees only their own shares: their bits and expiry, for the client to show.  A comment's shares are
        // its file's (section 10), shown with the file
        if (callerShare != null && callerShare.fileId == header.FileMetadata.File.FileId)
        {
            clientFileHeader.Shares = callerShares.Select(ShareRow.From).ToList();
        }

        return clientFileHeader;
    }

    /// <summary>
    /// Gets the <see cref="EncryptedKeyHeader"/> for the payload key using the payload's IV; null for a
    /// zero-knowledge drive's file, whose key header the server can't open
    /// </summary>
    public static EncryptedKeyHeader GetPayloadEncryptedKeyHeader(
        ServerFileHeader header,
        PayloadDescriptor payloadDescriptor,
        IOdinContext odinContext)
    {
        if (header == null)
        {
            return null;
        }

        if (ZkDriveFiles.IsClientLocked(header))
        {
            // No key header: the client opens a payload with the file's AES key and the payload's IV.  The read rule ran
            // when the header was read, and lets in a member of a Selective Share circle too (section 6), so there is
            // nothing to hand out or guard here
            return null;
        }

        if (header.FileMetadata.IsEncrypted)
        {
            var keyHeader = OpenWithStorageKey(header, odinContext);
            // The design is such that the client uses a different iv for each payload but the same aesKey;

            if (payloadDescriptor.Iv == null)
            {
                throw new OdinSystemException("payload descriptor is missing IV (initialization vector)");
            }

            //TODO: consider falling back

            keyHeader.Iv = payloadDescriptor.Iv;
            var clientSharedSecret = odinContext.PermissionsContext.SharedSecretKey;
            return EncryptedKeyHeader.EncryptKeyHeaderAes(keyHeader, keyHeader.Iv, ref clientSharedSecret);
        }

        return EncryptedKeyHeader.Empty();
    }

    /// <summary>
    /// Whether <paramref name="odinContext"/>'s caller is answered a file's <see cref="ClientFileMetadata.VersionUpdated"/>:
    /// a V2 request, or another identity's server, which relays it to its own V2 callers only
    /// (<see cref="Peer.Outgoing.Drive.Query.PeerDriveQueryService"/>)
    /// </summary>
    public static bool AnswersVersionUpdated(IOdinContext odinContext) =>
        odinContext.ApiVersion == 2 || odinContext.AuthContext == PeerAuthContexts.TransitCapi;

    /// <summary>When <paramref name="fileMetadata"/>'s file got its version tag; null for a header built with none</summary>
    public static UnixTimeUtc? VersionUpdatedOf(FileMetadata fileMetadata) =>
        fileMetadata.VersionTagModified == UnixTimeUtc.ZeroTime ? null : fileMetadata.VersionTagModified;

    /// <summary><see cref="VersionUpdatedOf"/>, for a caller it answers (<see cref="AnswersVersionUpdated"/>); null for others</summary>
    public static UnixTimeUtc? VersionUpdatedIfAnswered(FileMetadata fileMetadata, IOdinContext odinContext) =>
        AnswersVersionUpdated(odinContext) ? VersionUpdatedOf(fileMetadata) : null;

    private static ClientFileMetadata RedactFileMetadata(FileMetadata fileMetadata, IOdinContext odinContext)
    {
        var clientFile = new ClientFileMetadata
        {
            Created = fileMetadata.Created,
            Updated = fileMetadata.Updated,
            VersionUpdated = VersionUpdatedIfAnswered(fileMetadata, odinContext),

            TransitCreated = fileMetadata.TransitCreated,
            TransitUpdated = fileMetadata.TransitUpdated,

            AppData = fileMetadata.AppData,
            // LocalAppMetadata never leaves the identity: a peer's server, querying or syncing its feed, gets none (#2187)
            LocalAppData = PeerDirectWrites.IsPeerToken(odinContext) ? null : fileMetadata.LocalAppData,

            GlobalTransitId = fileMetadata.GlobalTransitId,
            IsEncrypted = fileMetadata.IsEncrypted,
            SenderOdinId = fileMetadata.SenderOdinId,
            OriginalAuthor = fileMetadata.OriginalAuthor,
            ReferencedFile = fileMetadata.ReferencedFile,
            ReactionPreview = fileMetadata.ReactionPreview,
            Payloads = fileMetadata.Payloads,
            VersionTag = fileMetadata.VersionTag.GetValueOrDefault(),
            DataSource = fileMetadata.DataSource,
            Ttl = fileMetadata.Ttl
        };
        
        return clientFile;
    }

    public static ThumbnailDescriptor FindMatchingThumbnail(List<ThumbnailDescriptor> thumbs, int width, int height, bool directMatchOnly)
    {
        if (null == thumbs || !thumbs.Any())
        {
            return null;
        }

        var directMatchingThumb = thumbs.SingleOrDefault(t => t.PixelHeight == height && t.PixelWidth == width);
        if (null != directMatchingThumb)
        {
            return directMatchingThumb;
        }

        if (directMatchOnly)
        {
            return null;
        }

        int marginWidth = (width * 91) / 100;
        int marginHeight = (height * 91) / 100;

        var sorted = thumbs.OrderBy(t => t.PixelWidth * t.PixelHeight).ToList();
        var nextSizeUp = sorted.FirstOrDefault(t => t.PixelHeight >= marginHeight && t.PixelWidth >= marginWidth);

        if (null == nextSizeUp)
        {
            return sorted.LastOrDefault();
        }

        return nextSizeUp;
    }

    public static bool TryParseLastModifiedHeader(HttpContentHeaders headers, out UnixTimeUtc? lastModified)
    {
        if (headers?.TryGetValues(HttpHeaderConstants.LastModified, out var values) ?? false)
        {
            var lastModifiedValue = values.FirstOrDefault();

            const string dateTimePattern = "ddd, dd MMM yyyy HH:mm:ss 'GMT'";
            if (DateTimeOffset.TryParseExact(lastModifiedValue, dateTimePattern, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var result))
            {
                Instant instant = Instant.FromDateTimeOffset(result);
                lastModified = new UnixTimeUtc(instant);
                return true;
            }

            // if (lastModifiedValue != null && DateTime.TryParse(lastModifiedValue, out var lastModifiedDateTime))
            // {
            //     InstantPattern pattern = InstantPattern.ExtendedIso;
            //     ParseResult<Instant> parseResult = pattern.Parse(lastModifiedValue);
            //     if (parseResult.Success)
            //     {
            //         Instant instant = parseResult.Value;
            //         lastModified = new UnixTimeUtc(instant);
            //         return true;
            //     }
            // }
        }

        lastModified = null;
        return false;
    }

    public static string GetLastModifiedHeaderValue(UnixTimeUtc? lastModified)
    {
        var instant = (Instant)lastModified.GetValueOrDefault();
        return instant.ToDateTimeUtc().ToString("R");
    }

    public static string GetPayloadFileExtensionStarStar()
    {
        var bn = TenantPathManager.GetBasePayloadSearchMask();
        var r = $"{bn}{TenantPathManager.PayloadExtension}";

        return r;
    }
    
    public static Guid CreateVersionTag()
    {
        return SequentialGuid.CreateGuid();
    }
}