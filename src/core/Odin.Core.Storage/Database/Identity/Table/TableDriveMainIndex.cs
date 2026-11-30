using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Storage.Database.Identity.Connection;
using Odin.Core.Storage.Factory;
using Odin.Core.Time;
using Odin.Core.Util;

[assembly: InternalsVisibleTo("Odin.Services.Drives.DriveCore.Storage")]

namespace Odin.Core.Storage.Database.Identity.Table;

/// <summary>
/// Per-identity storage totals. <paramref name="TotalBytes"/> counts every row, including
/// soft-deleted tombstones (which keep a row and a header-sized byteCount);
/// <paramref name="ActiveBytes"/> counts only FileState.Active rows.
/// </summary>
public sealed record IdentityStorageStats(long Files, long TotalBytes, long ActiveBytes);

public class TableDriveMainIndex(
    ScopedIdentityConnectionFactory scopedConnectionFactory,
    OdinIdentity odinIdentity,
    ILogger<TableDriveMainIndex> logger)
    : TableDriveMainIndexCRUD(scopedConnectionFactory)
{
    /// <summary>
    /// What names the unique index on globalTransitId in a clash's error
    /// (<see cref="Exceptions.OdinDatabaseException.IsUniqueConstraintViolationOn"/>), and no other index of the table.
    /// Only this much of the column survives Postgres's naming: a migration keeps the table it replaces under its old
    /// name, constraints and all, so a later one's names are cut further and numbered, as
    /// "drivemainindexmigrationsv2026_identityid_driveid_globaltra_key1" (seen on Postgres 16).
    /// </summary>
    public const string GlobalTransitIdIndexMarker = "global";

    private readonly ScopedIdentityConnectionFactory _scopedConnectionFactory = scopedConnectionFactory;

    // Every write that stamps modified is here, hand-written: it runs in a transaction (the identity's writer lock,
    // #2220) and tells the connection factory a stamp ahead of the clock (NoteStamp, #2236), which the change feed's
    // ordering rests on.
    // The generated TryInsertAsync, UpsertAsync and UpdateAsync of TableDriveMainIndexCRUD do neither: they must not be
    // called or exposed for this table; a write they would do gets its own method here. The one exception is the
    // generated ImportRowAsync, used by an identity import: it copies a row's modified as it was, it doesn't stamp it.

    internal async Task<List<DriveMainIndexRecord>> GetAllByDriveIdAsync(Guid driveId)
    {
        return await base.GetAllByDriveIdAsync(odinIdentity, driveId);
    }

    internal async Task<DriveMainIndexRecord> GetByUniqueIdAsync(Guid driveId, Guid uniqueId)
    {
        return await base.GetByUniqueIdAsync(odinIdentity, driveId, uniqueId);
    }

    internal async Task<DriveMainIndexRecord> GetByGlobalTransitIdAsync(Guid driveId, Guid globalTransitId)
    {
        return await base.GetByGlobalTransitIdAsync(odinIdentity, driveId, globalTransitId);
    }

    internal async Task<DriveMainIndexRecord> GetAsync(Guid driveId, Guid fileId)
    {
        return await base.GetAsync(odinIdentity, driveId, fileId);
    }

    internal new async Task<int> InsertAsync(DriveMainIndexRecord item)
    {
        item.identityId = odinIdentity;
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var tx = await cn.BeginStackedTransactionAsync(); // the identity's writer lock (#2220)
        var n = await base.InsertAsync(item); // stamps now, never ahead of the clock: nothing to note
        tx.Commit();
        return n;
    }

    internal async Task<int> DeleteAsync(Guid driveId, Guid fileId)
    {
        return await base.DeleteAsync(odinIdentity, driveId, fileId);
    }

    /// <summary>
    /// Deletes the row only while its header is still at <paramref name="expectedVersionTag"/>; 0 when it has moved on
    /// (or is gone), so a delete cannot wipe a write it has not seen
    /// </summary>
    internal async Task<int> DeleteIfVersionTagAsync(Guid driveId, Guid fileId, Guid expectedVersionTag)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var deleteCommand = cn.CreateCommand();

        deleteCommand.CommandText =
            "DELETE FROM driveMainIndex WHERE identityId=@identityId AND driveId=@driveId AND fileId=@fileId AND hdrVersionTag=@hdrVersionTag;";

        deleteCommand.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        deleteCommand.AddParameter("@driveId", DbType.Binary, driveId);
        deleteCommand.AddParameter("@fileId", DbType.Binary, fileId);
        deleteCommand.AddParameter("@hdrVersionTag", DbType.Binary, expectedVersionTag);

        return await deleteCommand.ExecuteNonQueryAsync();
    }

    internal DriveMainIndexRecord ReadAllColumns(DbDataReader rdr, Guid driveId)
    {
        return ReadRecordFromReader1(rdr, odinIdentity.IdentityId, driveId);
    }

    // REMOVED TransferHistory and ReactionSummary and localAppData by hand
    /// <param name="newFile">False for a change of a stored file: only an UPDATE of the row at <c>item.hdrVersionTag</c>,
    /// so a file hard-deleted since it was read isn't recreated from the header read before the delete (#1963).  A row
    /// that is gone is fileNotFound; one at another version, versionTagMismatch.</param>
    internal virtual async Task<int> UpsertAllButReactionsAndTransferAsync(DriveMainIndexRecord item, Guid? useThisNewVersionTag = null,
        bool newFile = true)
    {
        if (useThisNewVersionTag == null)
            useThisNewVersionTag = SequentialGuid.CreateGuid();
        else if (useThisNewVersionTag == Guid.Empty)
            throw new ArgumentException("useThisNewVersionTag not allowed to be an empty guid");

        if (item.hdrVersionTag == useThisNewVersionTag)
            throw new ArgumentException("useThisNewVersionTag==item.hdrVersionTag : Fy fy, skamme skamme, man må ikke snyde");

        logger.LogDebug("We are trying to go from version tag {this} to version tag {that}", item.hdrVersionTag, useThisNewVersionTag);
        
        // If it is a new file, and the caller likely didn't set a VersionTag, we'll assign it the new version
        if (item.hdrVersionTag == Guid.Empty)
            item.hdrVersionTag = useThisNewVersionTag.Value;

        item.Validate();

        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var upsertCommand = cn.CreateCommand();
        await using var tx = await cn.BeginStackedTransactionAsync(); // The SQL below requires a transaction

        string sqlNowStr = upsertCommand.SqlNow();
        // Every write here gives the row a new version tag, so its time is also versionTagModified: one expression, which
        // reads the old row and a clock that holds still for the statement in both databases, sets both
        string newModified = $"{upsertCommand.SqlMax()}(driveMainIndex.modified+1,{sqlNowStr})";

        var set =
            $"SET globalTransitId=COALESCE(driveMainIndex.globalTransitId, @globalTransitId),fileState = @fileState,requiredSecurityGroup = @requiredSecurityGroup,fileSystemType = @fileSystemType,userDate = @userDate,fileType = @fileType,dataType = @dataType,archivalStatus = @archivalStatus,historyStatus = @historyStatus,senderId = @senderId,groupId = @groupId,uniqueId = @uniqueId,byteCount = @byteCount,hdrEncryptedKeyHeader = @hdrEncryptedKeyHeader,hdrVersionTag = @newVersionTag,hdrAppData = @hdrAppData,hdrServerData = @hdrServerData,hdrFileMetaData = @hdrFileMetaData,hdrTmpDriveAlias = @hdrTmpDriveAlias,hdrTmpDriveType = @hdrTmpDriveType,versionTagModified = {newModified},modified = {newModified} ";

        upsertCommand.CommandText = newFile
            ? "INSERT INTO driveMainIndex (identityId,driveId,fileId,globalTransitId,fileState,requiredSecurityGroup,fileSystemType,userDate,fileType,dataType,archivalStatus,historyStatus,senderId,groupId,uniqueId,byteCount,hdrEncryptedKeyHeader,hdrVersionTag,hdrAppData,hdrServerData,hdrFileMetaData,hdrTmpDriveAlias,hdrTmpDriveType,versionTagModified,created,modified) " +
              $"VALUES (@identityId,@driveId,@fileId,@globalTransitId,@fileState,@requiredSecurityGroup,@fileSystemType,@userDate,@fileType,@dataType,@archivalStatus,@historyStatus,@senderId,@groupId,@uniqueId,@byteCount,@hdrEncryptedKeyHeader,@hdrVersionTag,@hdrAppData,@hdrServerData,@hdrFileMetaData,@hdrTmpDriveAlias,@hdrTmpDriveType,{sqlNowStr},{sqlNowStr},{sqlNowStr}) " +
              "ON CONFLICT (identityId,driveId,fileId) DO UPDATE " + set +
              "WHERE driveMainIndex.hdrVersionTag = @hdrVersionTag " +
              $"RETURNING created,modified,rowId,versionTagModified,{sqlNowStr};"
            : "UPDATE driveMainIndex " + set +
              "WHERE identityId = @identityId AND driveId = @driveId AND fileId = @fileId AND hdrVersionTag = @hdrVersionTag " +
              $"RETURNING created,modified,rowId,versionTagModified,{sqlNowStr};";

        upsertCommand.AddParameter("@identityId", DbType.Binary, item.identityId);
        upsertCommand.AddParameter("@driveId", DbType.Binary, item.driveId);
        upsertCommand.AddParameter("@fileId", DbType.Binary, item.fileId);
        upsertCommand.AddParameter("@globalTransitId", DbType.Binary, item.globalTransitId);
        upsertCommand.AddParameter("@fileState", DbType.Int32, item.fileState);
        upsertCommand.AddParameter("@requiredSecurityGroup", DbType.Int32, item.requiredSecurityGroup);
        upsertCommand.AddParameter("@fileSystemType", DbType.Int32, item.fileSystemType);
        upsertCommand.AddParameter("@userDate", DbType.Int64, item.userDate.milliseconds);
        upsertCommand.AddParameter("@fileType", DbType.Int32, item.fileType);
        upsertCommand.AddParameter("@dataType", DbType.Int32, item.dataType);
        upsertCommand.AddParameter("@archivalStatus", DbType.Int32, item.archivalStatus);
        upsertCommand.AddParameter("@historyStatus", DbType.Int32, item.historyStatus);
        upsertCommand.AddParameter("@senderId", DbType.String, item.senderId);
        upsertCommand.AddParameter("@groupId", DbType.Binary, item.groupId);
        upsertCommand.AddParameter("@uniqueId", DbType.Binary, item.uniqueId);
        upsertCommand.AddParameter("@byteCount", DbType.Int64, item.byteCount);
        upsertCommand.AddParameter("@hdrEncryptedKeyHeader", DbType.String, item.hdrEncryptedKeyHeader);
        upsertCommand.AddParameter("@hdrVersionTag", DbType.Binary, item.hdrVersionTag);
        upsertCommand.AddParameter("@hdrAppData", DbType.String, item.hdrAppData);
        // upsertCommand.AddParameter("@hdrLocalVersionTag", DbType.Binary, item.hdrLocalVersionTag);
        // upsertCommand.AddParameter("@hdrLocalAppData", DbType.String, item.hdrLocalAppData);
        // upsertCommand.AddParameter("@hdrReactionSummary", DbType.String, item.hdrReactionSummary);
        upsertCommand.AddParameter("@hdrServerData", DbType.String, item.hdrServerData);
        // upsertCommand.AddParameter("@hdrTransferHistory", DbType.String, item.hdrTransferHistory);
        upsertCommand.AddParameter("@hdrFileMetaData", DbType.String, item.hdrFileMetaData);
        upsertCommand.AddParameter("@hdrTmpDriveAlias", DbType.Binary, item.hdrTmpDriveAlias);
        upsertCommand.AddParameter("@hdrTmpDriveType", DbType.Binary, item.hdrTmpDriveType);
        upsertCommand.AddParameter("@newVersionTag", DbType.Binary, useThisNewVersionTag.Value);

        using (var rdr = await upsertCommand.ExecuteReaderAsync(CommandBehavior.SingleRow))
        {
            tx.Commit();
            if (await rdr.ReadAsync())
            {
                long created = (long)rdr[0];
                long modified = (long)rdr[1];
                item.created = new UnixTimeUtc(created);
                item.modified = new UnixTimeUtc(modified);
                _scopedConnectionFactory.NoteStamp(modified, Convert.ToInt64(rdr[4]));

                if (modified != created)
                {
                    item.hdrVersionTag = useThisNewVersionTag.Value;
                }

                item.rowId = (long)rdr[2];
                item.versionTagModified = new UnixTimeUtc((long)rdr[3]);
                return 1;
            }
        }

        if (!newFile && await GetAsync(item.driveId, item.fileId) == null)
        {
            logger.LogDebug("No file {fileId} to update; it was deleted after it was read", item.fileId);
            throw new OdinClientException($"No such file {item.fileId}", OdinClientErrorCode.FileNotFound);
        }

        logger.LogDebug("Mismatching version tag {versionTag}", item.hdrVersionTag);
        throw new OdinClientException($"Mismatching version tag {item.hdrVersionTag}", OdinClientErrorCode.VersionTagMismatch);

    }

    internal async Task<(int, long)> UpdateReactionSummaryAsync(Guid driveId, Guid fileId, string reactionSummary)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var tx = await cn.BeginStackedTransactionAsync(); // the identity's writer lock (#2220)
        await using var updateCommand = cn.CreateCommand();

        string sqlNowStr = updateCommand.SqlNow();
        updateCommand.CommandText =
            $"UPDATE driveMainIndex SET modified={updateCommand.SqlMax()}(driveMainIndex.modified+1,{sqlNowStr}),hdrReactionSummary=@hdrReactionSummary " +
            $"WHERE identityId=@identityId AND driveid=@driveId AND fileId=@fileId RETURNING driveMainIndex.modified,{sqlNowStr};";

        updateCommand.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        updateCommand.AddParameter("@driveId", DbType.Binary, driveId);
        updateCommand.AddParameter("@fileId", DbType.Binary, fileId);
        updateCommand.AddParameter("@hdrReactionSummary", DbType.String, reactionSummary);

        using (var rdr = await updateCommand.ExecuteReaderAsync(CommandBehavior.Default))
        {
            tx.Commit();
            if (await rdr.ReadAsync())
            {
                var modified = (rdr[0] == DBNull.Value) ? 0 : (Int64)rdr[0];
                _scopedConnectionFactory.NoteStamp(modified, Convert.ToInt64(rdr[1]));
                return (1, modified);
            }
        }

        return (0, 0);
    }

    internal async Task<(int, long)> UpdateTransferSummaryAsync(Guid driveId, Guid fileId, string transferHistory)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var tx = await cn.BeginStackedTransactionAsync(); // the identity's writer lock (#2220)
        await using var updateCommand = cn.CreateCommand();

        string sqlNowStr = updateCommand.SqlNow();

        updateCommand.CommandText =
            $"UPDATE driveMainIndex SET modified={updateCommand.SqlMax()}(driveMainIndex.modified+1,{sqlNowStr}), hdrTransferHistory=@hdrTransferHistory " +
            $"WHERE identityId=@identityId AND driveid=@driveId AND fileId=@fileId RETURNING driveMainIndex.modified,{sqlNowStr};";

        updateCommand.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        updateCommand.AddParameter("@driveId", DbType.Binary, driveId);
        updateCommand.AddParameter("@fileId", DbType.Binary, fileId);
        updateCommand.AddParameter("@hdrTransferHistory", DbType.String, transferHistory);

        using (var rdr = await updateCommand.ExecuteReaderAsync(CommandBehavior.Default))
        {
            tx.Commit();
            if (await rdr.ReadAsync())
            {
                var modified = (rdr[0] == DBNull.Value) ? 0 : (Int64)rdr[0];
                _scopedConnectionFactory.NoteStamp(modified, Convert.ToInt64(rdr[1]));
                return (1, modified);
            }
        }

        return (0, 0);
    }

    internal async Task<(Int64, Int64)> GetDriveSizeAsync(Guid driveId)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var sizeCommand = cn.CreateCommand();

        // Eh - byteCount shouldn't be able to be zero.... 
        sizeCommand.CommandText =
            """
            SELECT count(*), CAST(COALESCE(SUM(byteCount), 0) AS BIGINT)
            FROM drivemainindex
            WHERE identityId=@identityId AND driveid=@driveId;
            """;

        sizeCommand.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        sizeCommand.AddParameter("@driveId", DbType.Binary, driveId);

        using (var rdr = await sizeCommand.ExecuteReaderAsync(CommandBehavior.Default))
        {
            if (await rdr.ReadAsync())
            {
                var count = (rdr[0] == DBNull.Value) ? 0 : (Int64)rdr[0];
                var size = (rdr[1] == DBNull.Value) ? 0 : (Int64)rdr[1];
                return (count, size);
            }
        }

        return (-1, -1);
    }

    // FileState.Active (the enum lives in Odin.Services, which this layer cannot reference upward).
    private const int ActiveFileState = 1;

    internal async Task<long> GetNewestModifiedAsync(Guid driveId, int fileSystemType)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();

        // Newest server-set modified timestamp of an active file on the drive (0 when the drive has none).
        cmd.CommandText =
            """
            SELECT CAST(COALESCE(MAX(modified), 0) AS BIGINT)
            FROM drivemainindex
            WHERE identityId=@identityId AND driveId=@driveId AND fileSystemType=@fileSystemType AND fileState=@fileState;
            """;

        cmd.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        cmd.AddParameter("@driveId", DbType.Binary, driveId);
        cmd.AddParameter("@fileSystemType", DbType.Int32, fileSystemType);
        cmd.AddParameter("@fileState", DbType.Int32, ActiveFileState);

        var modified = 0L;
        await using (var rdr = await cmd.ExecuteReaderAsync())
        {
            if (await rdr.ReadAsync())
            {
                modified = rdr[0] == DBNull.Value ? 0 : (long)rdr[0];
            }
        }

        return modified;
    }

    internal async Task<long> GetTotalSizeAllDrivesAsync()
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();

        cmd.CommandText =
            """
            SELECT CAST(COALESCE(SUM(byteCount), 0) AS BIGINT)
            FROM DriveMainIndex
            WHERE identityId=@identityId;
            """;

        cmd.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);

        var size = 0L;
        await using (var rdr = await cmd.ExecuteReaderAsync())
        {
            if (await rdr.ReadAsync())
            {
                size = rdr[0] == DBNull.Value ? 0 : (long)rdr[0];
            }
        }

        return size;
    }

    /// <summary>
    /// File count and byte totals for this identity across every drive, in one pass.
    /// Used by the admin metrics endpoint; see also <see cref="GetTotalSizeAllDrivesAsync"/>,
    /// whose figure is the same as <see cref="IdentityStorageStats.TotalBytes"/>.
    /// </summary>
    internal async Task<IdentityStorageStats> GetIdentityStorageStatsAsync()
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();

        // CASE WHEN rather than SUM(...) FILTER (WHERE ...): FILTER is not portable to
        // every SQLite build we ship against, CASE WHEN is standard on both dialects.
        cmd.CommandText =
            """
            SELECT COUNT(*),
                   CAST(COALESCE(SUM(byteCount), 0) AS BIGINT),
                   CAST(COALESCE(SUM(CASE WHEN fileState=@fileState THEN byteCount ELSE 0 END), 0) AS BIGINT)
            FROM drivemainindex
            WHERE identityId=@identityId;
            """;

        cmd.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        cmd.AddParameter("@fileState", DbType.Int32, ActiveFileState);

        await using (var rdr = await cmd.ExecuteReaderAsync())
        {
            if (await rdr.ReadAsync())
            {
                var files = rdr[0] == DBNull.Value ? 0 : (long)rdr[0];
                var totalBytes = rdr[1] == DBNull.Value ? 0 : (long)rdr[1];
                var activeBytes = rdr[2] == DBNull.Value ? 0 : (long)rdr[2];
                return new IdentityStorageStats(files, totalBytes, activeBytes);
            }
        }

        return new IdentityStorageStats(0, 0, 0);
    }

    /// <summary>
    /// Updates local app metadata in the driveMainIndex table.
    /// </summary>
    /// <param name="driveId">The drive ID.</param>
    /// <param name="fileId">The file ID.</param>
    /// <param name="oldVersionTag">The expected current version tag.</param>
    /// <param name="newVersionTag">The new version tag to set.</param>
    /// <param name="localMetadataJson">The new metadata JSON.</param>
    /// <returns>Returns false if the row doesn't exist, throws an exception on version tag mismatch, and returns true if updated successfully.</returns>
    /// <exception cref="OdinClientException">Thrown if the version tag mismatches.</exception>
    /// <exception cref="ArgumentException">Thrown if newVersionTag equals oldVersionTag or is empty.</exception>
    internal async Task<bool> UpdateLocalAppMetadataAsync(Guid driveId, Guid fileId, Guid oldVersionTag, Guid newVersionTag,
        string localMetadataJson)
    {
        newVersionTag.AssertGuidNotEmpty();

        if (oldVersionTag == newVersionTag)
            throw new ArgumentException("newVersionTag==oldVersionTag : Fy fy, skamme skamme, man må ikke snyde");


        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var tx = await cn.BeginStackedTransactionAsync(); // The SQL below requires a transaction

        string sqlNowStr;

        using (var selectCommand = cn.CreateCommand())
        {
            sqlNowStr = selectCommand.SqlNow();
            string forUpdate;
            if (_scopedConnectionFactory.DatabaseType == DatabaseType.Sqlite)
                forUpdate = "";
            else
                forUpdate = "FOR UPDATE";

            selectCommand.CommandText =
                $"SELECT 1 FROM driveMainIndex WHERE identityId = @identityId AND driveId = @driveId AND fileId = @fileId {forUpdate};";

            var param1 = selectCommand.CreateParameter();
            var param2 = selectCommand.CreateParameter();
            var param3 = selectCommand.CreateParameter();
            param1.ParameterName = "@identityId";
            param2.ParameterName = "@driveId";
            param3.ParameterName = "@fileId";
            selectCommand.Parameters.Add(param1);
            selectCommand.Parameters.Add(param2);
            selectCommand.Parameters.Add(param3);
            param1.Value = odinIdentity.IdentityIdAsByteArray();
            param2.Value = driveId.ToByteArray();
            param3.Value = fileId.ToByteArray();

            var result = await selectCommand.ExecuteScalarAsync();
            bool rowExists = result != null;

            if (rowExists == false)
                return false; // The item doesn't exist
        }


        await using var updateCommand = cn.CreateCommand();
        // We unfortunately need the row_check to differentiate between not-found and version tag mismatch
        updateCommand.CommandText =
            $"""
             UPDATE driveMainIndex
             SET hdrLocalVersionTag = @newVersionTag, hdrLocalAppData = @hdrLocalAppData, modified = {updateCommand.SqlMax()}(driveMainIndex.modified+1,{sqlNowStr})
             WHERE identityId = @identityId AND driveId = @driveId AND fileId = @fileId
                   AND COALESCE(hdrLocalVersionTag, @emptyGuid) = @hdrLocalVersionTag
             RETURNING modified, {sqlNowStr}
             """;

        var sparam1 = updateCommand.CreateParameter();
        var sparam2 = updateCommand.CreateParameter();
        var sparam3 = updateCommand.CreateParameter();
        var sparam4 = updateCommand.CreateParameter();
        var sparam5 = updateCommand.CreateParameter();
        var newVersionTagParam = updateCommand.CreateParameter();
        var contentParam = updateCommand.CreateParameter();

        sparam1.ParameterName = "@identityId";
        sparam2.ParameterName = "@driveId";
        sparam3.ParameterName = "@fileId";
        sparam4.ParameterName = "@hdrLocalVersionTag";
        sparam5.ParameterName = "@emptyGuid";
        newVersionTagParam.ParameterName = "@newVersionTag";
        contentParam.ParameterName = "@hdrLocalAppData";


        updateCommand.Parameters.Add(sparam1);
        updateCommand.Parameters.Add(sparam2);
        updateCommand.Parameters.Add(sparam3);
        updateCommand.Parameters.Add(sparam4);
        updateCommand.Parameters.Add(sparam5);
        updateCommand.Parameters.Add(newVersionTagParam);
        updateCommand.Parameters.Add(contentParam);

        sparam1.Value = odinIdentity.IdentityIdAsByteArray();
        sparam2.Value = driveId.ToByteArray();
        sparam3.Value = fileId.ToByteArray();
        sparam4.Value = oldVersionTag.ToByteArray();
        sparam5.Value = Guid.Empty.ToByteArray();
        newVersionTagParam.Value = newVersionTag.ToByteArray();
        contentParam.Value = localMetadataJson;

        using (var rdr = await updateCommand.ExecuteReaderAsync(CommandBehavior.Default))
        {
            if (!await rdr.ReadAsync())
                throw new OdinClientException($"Mismatching version tag {oldVersionTag}", OdinClientErrorCode.VersionTagMismatch);

            _scopedConnectionFactory.NoteStamp(Convert.ToInt64(rdr[0]), Convert.ToInt64(rdr[1]));
        }

        tx.Commit();

        return true;
    }


    /// <summary>
    /// For defragmenter only. Updates the byteCount column in the DB.
    /// </summary>
    internal async Task<int> UpdateByteCountAsync(Guid driveId, Guid fileId, long byteCount)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();

        cmd.CommandText =
            $"UPDATE drivemainindex SET byteCount=@bcount WHERE identityId = @identityId AND driveId = @driveId AND fileid = @fileId;";

        cmd.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        cmd.AddParameter("@driveId", DbType.Binary, driveId);
        cmd.AddParameter("@fileId", DbType.Binary, fileId);
        cmd.AddParameter("@bcount", DbType.Int64, byteCount);

        return await cmd.ExecuteNonQueryAsync();
    }


    /// <summary>
    /// Each file's id, version tag and key header on a drive, deleted files included; for relabelling key headers
    /// when a drive goes zero knowledge, without reading every row whole.
    /// </summary>
    internal async Task<List<(Guid FileId, Guid VersionTag, string EncryptedKeyHeader)>> GetKeyHeadersByDriveIdAsync(Guid driveId)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();

        cmd.CommandText =
            "SELECT fileId, hdrVersionTag, hdrEncryptedKeyHeader FROM drivemainindex WHERE identityId = @identityId AND driveId = @driveId;";
        cmd.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        cmd.AddParameter("@driveId", DbType.Binary, driveId);

        var result = new List<(Guid, Guid, string)>();
        await using var rdr = await cmd.ExecuteReaderAsync(CommandBehavior.Default);
        while (await rdr.ReadAsync())
        {
            result.Add((new Guid((byte[])rdr[0]), new Guid((byte[])rdr[1]), (string)rdr[2]));
        }

        return result;
    }


    /// <summary>
    /// Sets only the key header of a file still at <paramref name="versionTag"/>: version tag and modified stay as they
    /// are.  For relabelling key headers when a drive goes zero knowledge, and for a key holder's transform of deposits.
    /// 0 when the file moved on (or is gone).
    /// </summary>
    internal async Task<int> UpdateEncryptedKeyHeaderAsync(Guid driveId, Guid fileId, Guid versionTag, string hdrEncryptedKeyHeader)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();

        cmd.CommandText =
            "UPDATE drivemainindex SET hdrEncryptedKeyHeader=@hdrEncryptedKeyHeader " +
            "WHERE identityId = @identityId AND driveId = @driveId AND fileid = @fileId AND hdrVersionTag = @hdrVersionTag;";

        cmd.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        cmd.AddParameter("@driveId", DbType.Binary, driveId);
        cmd.AddParameter("@fileId", DbType.Binary, fileId);
        cmd.AddParameter("@hdrVersionTag", DbType.Binary, versionTag);
        cmd.AddParameter("@hdrEncryptedKeyHeader", DbType.String, hdrEncryptedKeyHeader);

        return await cmd.ExecuteNonQueryAsync();
    }


    /// <summary>
    /// The file's row, locked until the caller's transaction ends (FOR UPDATE on Postgres; SQLite serialises writers
    /// anyway), or null when there is none: for a write that must see the row stay as it read it, such as a share, which
    /// a hard delete running alongside mustn't outlive (docs/selective-share-pr3-plan.md, section 3).
    /// </summary>
    internal async Task<DriveMainIndexRecord> GetLockedAsync(Guid driveId, Guid fileId)
    {
        return await GetLockedRequiredSecurityGroupAsync(driveId, fileId) == null ? null : await GetAsync(driveId, fileId);
    }

    /// <summary>
    /// The file's required security group, its row locked until the caller's transaction ends, in one statement; null
    /// when there is no file.
    /// </summary>
    internal async Task<int?> GetLockedRequiredSecurityGroupAsync(Guid driveId, Guid fileId)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();
        var forUpdate = _scopedConnectionFactory.DatabaseType == DatabaseType.Sqlite ? "" : "FOR UPDATE";
        cmd.CommandText = "SELECT requiredSecurityGroup FROM driveMainIndex " +
                          $"WHERE identityId = @identityId AND driveId = @driveId AND fileId = @fileId {forUpdate};";
        cmd.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        cmd.AddParameter("@driveId", DbType.Binary, driveId);
        cmd.AddParameter("@fileId", DbType.Binary, fileId);
        return await cmd.ExecuteScalarAsync() is { } group and not DBNull ? Convert.ToInt32(group) : null;
    }

    /// <summary>
    /// Moves the file's modified and keeps its version tag: a change to who may see the file, not to the file (decision
    /// 6 of docs/selective-share-plan.md). With <paramref name="requiredSecurityGroup"/>, also sets the file's group, in
    /// the column the query filters on and in the header's server data the readers take it from.
    /// </summary>
    internal async Task<int> TouchKeepingVersionTagAsync(Guid driveId, Guid fileId, int? requiredSecurityGroup = null,
        string hdrServerData = null)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var tx = await cn.BeginStackedTransactionAsync(); // the identity's writer lock (#2220)
        await using var touchCommand = cn.CreateCommand();
        var group = requiredSecurityGroup.HasValue ? ", requiredSecurityGroup = @requiredSecurityGroup, hdrServerData = @hdrServerData" : "";
        touchCommand.CommandText =
            $"UPDATE driveMainIndex SET modified = {touchCommand.SqlMax()}(driveMainIndex.modified+1,{touchCommand.SqlNow()}){group} " +
            $"WHERE identityId = @identityId AND driveId = @driveId AND fileId = @fileId RETURNING modified,{touchCommand.SqlNow()};";
        touchCommand.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        touchCommand.AddParameter("@driveId", DbType.Binary, driveId);
        touchCommand.AddParameter("@fileId", DbType.Binary, fileId);
        if (requiredSecurityGroup.HasValue)
        {
            touchCommand.AddParameter("@requiredSecurityGroup", DbType.Int32, requiredSecurityGroup.Value);
            touchCommand.AddParameter("@hdrServerData", DbType.String, hdrServerData);
        }

        var n = 0;
        using (var rdr = await touchCommand.ExecuteReaderAsync(CommandBehavior.Default))
        {
            if (await rdr.ReadAsync())
            {
                _scopedConnectionFactory.NoteStamp(Convert.ToInt64(rdr[0]), Convert.ToInt64(rdr[1]));
                n = 1;
            }
        }

        tx.Commit();
        return n;
    }

    /// <summary>
    /// For testing only. Updates the updatedTimestamp for the supplied item.
    /// </summary>
    /// <param name="fileId">Item to touch</param>
    internal async Task<(int, long)> TestTouchAsync(Guid driveId, Guid fileId)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var tx = await cn.BeginStackedTransactionAsync(); // the identity's writer lock (#2220)
        await using var touchCommand = cn.CreateCommand();

        string sqlNowStr = touchCommand.SqlNow();

        touchCommand.CommandText =
            $"UPDATE drivemainindex SET modified={touchCommand.SqlMax()}(driveMainIndex.modified+1,{sqlNowStr}) WHERE identityId = @identityId AND driveId = @driveId AND fileid = @fileId RETURNING modified,{sqlNowStr};";

        touchCommand.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        touchCommand.AddParameter("@driveId", DbType.Binary, driveId);
        touchCommand.AddParameter("@fileId", DbType.Binary, fileId);

        using (var rdr = await touchCommand.ExecuteReaderAsync(CommandBehavior.Default))
        {
            tx.Commit();
            if (await rdr.ReadAsync())
            {
                var modified = (long)rdr[0];
                _scopedConnectionFactory.NoteStamp(modified, Convert.ToInt64(rdr[1]));
                return (1, modified);
            }
        }

        return (0, 0);
    }

    /// <summary>
    /// For testing only. Sets modified for the supplied item, e.g. ahead of now.
    /// </summary>
    internal async Task<int> TestSetModifiedAsync(Guid driveId, Guid fileId, UnixTimeUtc modified)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();

        cmd.CommandText =
            "UPDATE drivemainindex SET modified = @modified WHERE identityId = @identityId AND driveId = @driveId AND fileid = @fileId;";

        cmd.AddParameter("@modified", DbType.Int64, modified.milliseconds);
        cmd.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        cmd.AddParameter("@driveId", DbType.Binary, driveId);
        cmd.AddParameter("@fileId", DbType.Binary, fileId);

        return await cmd.ExecuteNonQueryAsync();
    }

    // For defragmenter only (that's why it's internal)
    // Copy of UpdateAsync with Validation() and modified time removed
    // It does NOT update reactionSummary and transferHistory and localAppData! 
    // (for the same reason the regular one doesn't)
    internal async Task<int> RawUpdateAsync(DriveMainIndexRecord item)
    {
        // Skip vaildation deliberately: item.Validate();
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var updateCommand = cn.CreateCommand();
        {
            // item.Validate();

            string sqlNowStr = updateCommand.SqlNow();
            updateCommand.CommandText = "UPDATE DriveMainIndex " +
                                        $"SET globalTransitId = @globalTransitId,fileState = @fileState,requiredSecurityGroup = @requiredSecurityGroup,fileSystemType = @fileSystemType,userDate = @userDate,fileType = @fileType,dataType = @dataType,archivalStatus = @archivalStatus,historyStatus = @historyStatus,senderId = @senderId,groupId = @groupId,uniqueId = @uniqueId,byteCount = @byteCount,hdrEncryptedKeyHeader = @hdrEncryptedKeyHeader,hdrVersionTag = @hdrVersionTag,hdrAppData = @hdrAppData,hdrServerData = @hdrServerData,hdrFileMetaData = @hdrFileMetaData,hdrTmpDriveAlias = @hdrTmpDriveAlias,hdrTmpDriveType = @hdrTmpDriveType " +
                                        "WHERE (identityId = @identityId AND driveId = @driveId AND fileId = @fileId) " +
                                        "RETURNING created,modified,rowId;";

            updateCommand.AddParameter("@identityId", DbType.Binary, item.identityId);
            updateCommand.AddParameter("@driveId", DbType.Binary, item.driveId);
            updateCommand.AddParameter("@fileId", DbType.Binary, item.fileId);
            updateCommand.AddParameter("@globalTransitId", DbType.Binary, item.globalTransitId);
            updateCommand.AddParameter("@fileState", DbType.Int32, item.fileState);
            updateCommand.AddParameter("@requiredSecurityGroup", DbType.Int32, item.requiredSecurityGroup);
            updateCommand.AddParameter("@fileSystemType", DbType.Int32, item.fileSystemType);
            updateCommand.AddParameter("@userDate", DbType.Int64, item.userDate.milliseconds);
            updateCommand.AddParameter("@fileType", DbType.Int32, item.fileType);
            updateCommand.AddParameter("@dataType", DbType.Int32, item.dataType);
            updateCommand.AddParameter("@archivalStatus", DbType.Int32, item.archivalStatus);
            updateCommand.AddParameter("@historyStatus", DbType.Int32, item.historyStatus);
            updateCommand.AddParameter("@senderId", DbType.String, item.senderId);
            updateCommand.AddParameter("@groupId", DbType.Binary, item.groupId);
            updateCommand.AddParameter("@uniqueId", DbType.Binary, item.uniqueId);
            updateCommand.AddParameter("@byteCount", DbType.Int64, item.byteCount);
            updateCommand.AddParameter("@hdrEncryptedKeyHeader", DbType.String, item.hdrEncryptedKeyHeader);
            updateCommand.AddParameter("@hdrVersionTag", DbType.Binary, item.hdrVersionTag);
            updateCommand.AddParameter("@hdrAppData", DbType.String, item.hdrAppData);
            // updateCommand.AddParameter("@hdrLocalVersionTag", DbType.Binary, item.hdrLocalVersionTag);
            // updateCommand.AddParameter("@hdrLocalAppData", DbType.String, item.hdrLocalAppData);
            // updateCommand.AddParameter("@hdrReactionSummary", DbType.String, item.hdrReactionSummary);
            updateCommand.AddParameter("@hdrServerData", DbType.String, item.hdrServerData);
            // updateCommand.AddParameter("@hdrTransferHistory", DbType.String, item.hdrTransferHistory);
            updateCommand.AddParameter("@hdrFileMetaData", DbType.String, item.hdrFileMetaData);
            updateCommand.AddParameter("@hdrTmpDriveAlias", DbType.Binary, item.hdrTmpDriveAlias);
            updateCommand.AddParameter("@hdrTmpDriveType", DbType.Binary, item.hdrTmpDriveType);

            await using var rdr = await updateCommand.ExecuteReaderAsync(CommandBehavior.SingleRow);
            if (await rdr.ReadAsync())
            {
                long created = (long)rdr[0];
                item.created = new UnixTimeUtc(created);
                long modified = (long)rdr[1];
                item.modified = new UnixTimeUtc((long)modified);
                item.rowId = (long)rdr[2];
                return 1;
            }

            return 0;
        }
    }

    public async Task<(List<DriveMainIndexRecord>, Int64? nextCursor)> PagingByRowIdAsync(int count, Int64? inCursor)
    {
        return await base.PagingByRowIdAsync(count, odinIdentity.IdentityId, inCursor);
    }

    /// <summary>
    /// This identity's files with a rowId below <paramref name="belowRowId"/>, newest first, with just what it
    /// takes to find their payloads: the payload move walks every file this way.
    /// </summary>
    public async Task<List<FilePayloadRow>> GetFilePayloadRowsBelowAsync(long belowRowId, int count)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText =
            "SELECT rowId,driveId,fileId,hdrFileMetaData FROM DriveMainIndex " +
            "WHERE identityId = @identityId AND rowId < @rowId ORDER BY rowId DESC LIMIT @count;";
        cmd.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        cmd.AddParameter("@rowId", DbType.Int64, belowRowId);
        cmd.AddParameter("@count", DbType.Int64, count);

        var result = new List<FilePayloadRow>();
        await using var rdr = await cmd.ExecuteReaderAsync();
        while (await rdr.ReadAsync())
        {
            result.Add(ReadFilePayloadRow(rdr));
        }

        return result;
    }

    /// <summary>One file's header, as <see cref="GetFilePayloadRowsBelowAsync"/> reads it; null if there is no such file.</summary>
    public async Task<FilePayloadRow> GetFilePayloadRowAsync(Guid driveId, Guid fileId)
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText =
            "SELECT rowId,driveId,fileId,hdrFileMetaData FROM DriveMainIndex " +
            "WHERE identityId = @identityId AND driveId = @driveId AND fileId = @fileId;";
        cmd.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        cmd.AddParameter("@driveId", DbType.Binary, driveId);
        cmd.AddParameter("@fileId", DbType.Binary, fileId);

        await using var rdr = await cmd.ExecuteReaderAsync();
        return await rdr.ReadAsync() ? ReadFilePayloadRow(rdr) : null;
    }

    private static FilePayloadRow ReadFilePayloadRow(DbDataReader rdr) => new(
        (long)rdr[0],
        new Guid((byte[])rdr[1]),
        new Guid((byte[])rdr[2]),
        rdr[3] == DBNull.Value ? null : (string)rdr[3]);

    /// <summary>This identity's highest file rowId, or 0 if it has no files.</summary>
    public async Task<long> GetMaxRowIdAsync()
    {
        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT MAX(rowId) FROM DriveMainIndex WHERE identityId = @identityId;";
        cmd.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        var value = await cmd.ExecuteScalarAsync();
        return value is null or DBNull ? 0 : Convert.ToInt64(value);
    }
}

// FileMetaData is null for a row without a header
public sealed record FilePayloadRow(long RowId, Guid DriveId, Guid FileId, string FileMetaData);