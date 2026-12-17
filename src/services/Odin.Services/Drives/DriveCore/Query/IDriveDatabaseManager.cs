using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Odin.Core.Identity;
using Odin.Core.Storage;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Time;
using Odin.Services.Base;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Peer.Incoming.Drive.Transfer;

namespace Odin.Services.Drives.DriveCore.Query
{
    /// <summary>
    /// Surfaces functions of the DriveDatabase for a specific drive
    /// </summary>
    public interface IDriveDatabaseManager
    {
        /// <summary>
        /// Returns the fileId of recently modified files
        /// </summary>
        Task<(string, List<DriveMainIndexRecord>, bool hasMoreRows)> GetModifiedCoreAsync(
            StorageDrive drive,
            IOdinContext odinContext,
            FileSystemType fileSystemType,
            FileQueryParams qp,
            QueryModifiedResultOptions options);

        /// <summary>
        /// Returns a batch of file Ids
        /// </summary>
        /// <returns>
        /// (resultFirstCursor, resultLastCursor, cursorUpdatedTimestamp, fileId List);
        /// </returns>
        Task<(QueryBatchCursor, List<DriveMainIndexRecord>, bool hasMoreRows)> GetBatchCoreAsync(
            StorageDrive drive,
            IOdinContext odinContext,
            FileSystemType fileSystemType,
            FileQueryParams qp,
            QueryBatchResultOptions options,
            UnixTimeUtc? modifiedAfter = null);

        /// <summary>
        /// Saves the file to the database
        /// </summary>
        /// <param name="newFile">False for a change of a stored file: written only over the row as read, so a file
        /// hard-deleted since it was read isn't recreated (#1963)</param>
        Task SaveFileHeaderAsync(StorageDrive drive, ServerFileHeader metadata, Guid? useThisVersionTag, bool newFile);

        /// <summary>
        /// Todd says it aint soft and it aint hard ... mushy it is
        /// </summary>
        /// <returns></returns>
        Task SoftDeleteFileHeader(ServerFileHeader metadata);

        /// <summary>
        /// Deletes the file's header and index rows; with <paramref name="expectedVersionTag"/>, only while the header is
        /// still at that tag (4160 otherwise)
        /// </summary>
        Task HardDeleteFileHeaderAsync(StorageDrive drive, InternalDriveFileId file, Guid? expectedVersionTag = null);

        Task AddReactionAsync(StorageDrive drive, OdinId odinId, Guid fileId, string reaction, WriteSecondDatabaseRowBase markComplete);

        Task DeleteReactionsAsync(StorageDrive drive, OdinId odinId, Guid fileId);

        Task DeleteReactionAsync(StorageDrive drive, OdinId odinId, Guid fileId, string reaction);

        Task<(List<string>, int)> GetReactionsAsync(StorageDrive drive, Guid fileId);

        Task<(List<ReactionCount> reactions, int total)> GetReactionSummaryByFileAsync(StorageDrive drive, Guid fileId);

        Task<List<string>> GetReactionsByIdentityAndFileAsync(Guid driveId, OdinId identity, Guid fileId);

        Task<int> GetReactionCountByIdentityAsync(StorageDrive drive, OdinId odinId, Guid fileId);

        Task<(List<Reaction>, Int32? cursor)> GetReactionsByFileAsync(StorageDrive drive, int maxCount, int cursor, Guid fileId);

        Task<(Int64 fileCount, Int64 byteSize)> GetDriveSizeInfoAsync(StorageDrive drive);

        /// <summary>
        /// Returns the newest server-set modified timestamp (ms) of an active file on the drive for the given
        /// file system type, or 0 when the drive has no such files.
        /// </summary>
        Task<long> GetNewestModifiedAsync(Guid driveId, int fileSystemType);

        Task<DriveMainIndexRecord> GetByGlobalTransitIdAsync(Guid driveId, Guid globalTransitId, bool confirmAMiss = false);

        Task<DriveMainIndexRecord> GetByClientUniqueIdAsync(Guid driveId, Guid uniqueId, bool confirmAMiss = false);

        Task<ServerFileHeader> GetFileHeaderAsync(StorageDrive drive, Guid fileId, FileSystemType fileSystemType, bool confirmAMiss = false);

        /// <returns>The file's modified time, which saving the summary moves</returns>
        Task<UnixTimeUtc> SaveReactionSummary(StorageDrive drive, Guid fileId, ReactionSummary summary);
    }
}