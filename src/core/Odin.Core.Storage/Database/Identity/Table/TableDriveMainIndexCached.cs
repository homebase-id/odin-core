using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Odin.Core.Storage.Database.Identity.Table;

public sealed record DriveSize(long Count, long Size);

#nullable enable

public class TableDriveMainIndexCached : AbstractTableCaching
{
    /// <summary>The prefix of this cache's keys, with the table's version (<see cref="TableDriveMainIndexCacheKeys.KeyPrefix"/>)</summary>
    public static readonly string KeyPrefix = TableDriveMainIndexCacheKeys.KeyPrefix(nameof(TableDriveMainIndex));

    private readonly TableDriveMainIndex _table;
    private readonly TableDriveMainIndexCacheKeys _cacheKeys;

    public TableDriveMainIndexCached(TableDriveMainIndex table, IIdentityTransactionalCacheFactory cacheFactory) :
        base(cacheFactory, KeyPrefix, TableDriveMainIndexCacheKeys.RootInvalidationTag)
    {
        _table = table;
        _cacheKeys = new TableDriveMainIndexCacheKeys(Cache);
    }

    //

    private string GetCacheKey(Guid driveId)
    {
        return _cacheKeys.GetCacheKey(driveId);
    }

    //

    private string GetUniqueIdCacheKey(Guid driveId, Guid? uniqueId)
    {
        return _cacheKeys.GetUniqueIdCacheKey(driveId, uniqueId);
    }

    //

    private string GetGlobalTransitIdCacheKey(Guid driveId, Guid? globalTransitId)
    {
        return _cacheKeys.GetGlobalTransitIdCacheKey(driveId, globalTransitId);
    }

    //

    private string GetFileIdCacheKey(Guid driveId, Guid fileId)
    {
        return _cacheKeys.GetFileIdCacheKey(driveId, fileId);
    }

    //

    private string GetDriveSizeCacheKey(Guid driveId)
    {
        return _cacheKeys.GetDriveSizeCacheKey(driveId);
    }

    //

    private string GetTotalSizeAllDrivesCacheKey()
    {
        return _cacheKeys.GetTotalSizeAllDrivesCacheKey();
    }

    //

    private string GetIdentityStorageStatsCacheKey()
    {
        return _cacheKeys.GetIdentityStorageStatsCacheKey();
    }

    //

    private List<string> GetDriveIdTags(Guid driveId)
    {
        return _cacheKeys.GetDriveIdInvalidationTags(driveId);
    }

    //

    private Task InvalidateDriveAsync(Guid driveId)
    {
        return _cacheKeys.InvalidateDriveAsync(driveId);
    }

    /// <summary>The stored row, read past the cache and without a transaction</summary>
    public Task<DriveMainIndexRecord?> GetUncachedAsync(Guid driveId, Guid fileId) => _table.GetAsync(driveId, fileId);

    /// <summary>Drops one file's cached rows: by its file id, and by the unique id and global transit id given</summary>
    public Task InvalidateFileAsync(Guid driveId, Guid fileId, Guid? uniqueId, Guid? globalTransitId)
    {
        List<Func<Task>> removes = [Cache.CreateRemoveByKeyAction(GetFileIdCacheKey(driveId, fileId))];
        if (uniqueId.HasValue)
        {
            removes.Add(Cache.CreateRemoveByKeyAction(GetUniqueIdCacheKey(driveId, uniqueId)));
        }

        if (globalTransitId.HasValue)
        {
            removes.Add(Cache.CreateRemoveByKeyAction(GetGlobalTransitIdCacheKey(driveId, globalTransitId)));
        }

        return Cache.InvalidateAsync(removes);
    }

    //

    public async Task<List<DriveMainIndexRecord>> GetAllByDriveIdAsync(Guid driveId, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetListAsync(
            GetCacheKey(driveId),
            _ => _table.GetAllByDriveIdAsync(driveId),
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            GetDriveIdTags(driveId));
        return result;
    }

    //

    public async Task<DriveMainIndexRecord?> GetByUniqueIdAsync(Guid driveId, Guid uniqueId, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(
            GetUniqueIdCacheKey(driveId, uniqueId),
            _ => _table.GetByUniqueIdAsync(driveId, uniqueId),
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            GetDriveIdTags(driveId));
        return result;
    }

    //

    public async Task<DriveMainIndexRecord?> GetByGlobalTransitIdAsync(Guid driveId, Guid globalTransitId, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(
            GetGlobalTransitIdCacheKey(driveId, globalTransitId),
            _ => _table.GetByGlobalTransitIdAsync(driveId, globalTransitId),
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            GetDriveIdTags(driveId));
        return result;
    }

    //

    public async Task<DriveMainIndexRecord?> GetAsync(Guid driveId, Guid fileId, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(
            GetFileIdCacheKey(driveId, fileId),
            _ => _table.GetAsync(driveId, fileId),
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            GetDriveIdTags(driveId));
        return result;
    }

    //

    public Task<int> InsertAsync(DriveMainIndexRecord item) =>
        WriteAsync(() => _table.InsertAsync(item), () => InvalidateDriveAsync(item.driveId));

    //

    public Task<int> DeleteAsync(Guid driveId, Guid fileId) =>
        WriteAsync(() => _table.DeleteAsync(driveId, fileId), () => InvalidateDriveAsync(driveId));

    //

    public Task<int> UpsertAllButReactionsAndTransferAsync(
        DriveMainIndexRecord item,
        Guid? useThisNewVersionTag = null,
        bool newFile = true) =>
        WriteAsync(() => _table.UpsertAllButReactionsAndTransferAsync(item, useThisNewVersionTag, newFile),
            () => InvalidateDriveAsync(item.driveId));

    //

    public Task<(int, long)> UpdateReactionSummaryAsync(Guid driveId, Guid fileId, string reactionSummary) =>
        WriteAsync(() => _table.UpdateReactionSummaryAsync(driveId, fileId, reactionSummary),
            () => InvalidateDriveAsync(driveId));

    //

    public Task<(int, long)> UpdateTransferSummaryAsync(Guid driveId, Guid fileId, string transferHistory) =>
        WriteAsync(() => _table.UpdateTransferSummaryAsync(driveId, fileId, transferHistory),
            () => InvalidateDriveAsync(driveId));

    //

    public async Task<DriveSize> GetDriveSizeAsync(Guid driveId, TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetAsync(
            GetDriveSizeCacheKey(driveId),
            async _ =>
            {
                var (count, size) = await _table.GetDriveSizeAsync(driveId);
                return new DriveSize(count, size);
            },
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            GetDriveIdTags(driveId));
    }

    public async Task<long> GetNewestModifiedAsync(Guid driveId, int fileSystemType, TimeSpan? ttl = null)
    {
        // Cached with the drive's tags, so an upload (which invalidates them) keeps this fresh.
        return await Cache.GetOrSetAsync(
            $"NewestModified:{driveId}:{fileSystemType}",
            _ => _table.GetNewestModifiedAsync(driveId, fileSystemType),
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            GetDriveIdTags(driveId));
    }

    //

    public async Task<long> GetTotalSizeAllDrivesAsync(TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(
            GetTotalSizeAllDrivesCacheKey(),
            _ => _table.GetTotalSizeAllDrivesAsync(),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    /// <summary>
    /// The same total as <see cref="GetTotalSizeAllDrivesAsync"/>, read from the database: for the quota guard, which
    /// keeps its own (#2253), so it doesn't fill this cache with a total that a write in progress is about to change
    /// </summary>
    public Task<long> GetTotalSizeAllDrivesUncachedAsync() => _table.GetTotalSizeAllDrivesAsync();

    //

    public async Task<IdentityStorageStats> GetIdentityStorageStatsAsync(TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetAsync(
            GetIdentityStorageStatsCacheKey(),
            _ => _table.GetIdentityStorageStatsAsync(),
            ttl ?? DefaultTtl);
    }

    //

    public Task<bool> UpdateLocalAppMetadataAsync(
        Guid driveId,
        Guid fileId,
        Guid oldVersionTag,
        Guid newVersionTag,
        string localMetadataJson) =>
        WriteAsync(() => _table.UpdateLocalAppMetadataAsync(driveId, fileId, oldVersionTag, newVersionTag, localMetadataJson),
            () => InvalidateDriveAsync(driveId));

    // For defragmenter only
    public Task<int> RawUpdateAsync(DriveMainIndexRecord item) =>
        WriteAsync(() => _table.RawUpdateAsync(item), () => InvalidateDriveAsync(item.driveId));

    // For relabelling key headers when a drive goes zero knowledge (ZkDriveConversionService); not cached
    public Task<List<(Guid FileId, Guid VersionTag, string EncryptedKeyHeader)>> GetKeyHeadersByDriveIdAsync(Guid driveId) =>
        _table.GetKeyHeadersByDriveIdAsync(driveId);

    // For relabelling key headers when a drive goes zero knowledge (ZkDriveConversionService), and a key holder's
    // transform of deposits (DriveStorageServiceBase.TransformKeyHeadersAsync): sets only the key header, of each file
    // still at the version tag it was read at, leaving version tag and modified as they are; returns the files that had
    // moved on.  Invalidates the drive once, around them.
    public Task<List<Guid>> UpdateEncryptedKeyHeadersAsync(Guid driveId,
        IReadOnlyCollection<(Guid FileId, Guid VersionTag, string EncryptedKeyHeader)> headers) =>
        WriteAsync(async () =>
        {
            var moved = new List<Guid>();
            foreach (var (fileId, versionTag, encryptedKeyHeader) in headers)
            {
                if (await _table.UpdateEncryptedKeyHeaderAsync(driveId, fileId, versionTag, encryptedKeyHeader) == 0)
                {
                    moved.Add(fileId);
                }
            }

            return moved;
        }, () => InvalidateDriveAsync(driveId));

    //

    // For defragmenter only. Updates the byteCount column in the DB.
    public Task<int> UpdateByteCountAsync(Guid driveId, Guid fileId, long byteCount) =>
        WriteAsync(() => _table.UpdateByteCountAsync(driveId, fileId, byteCount), () => InvalidateDriveAsync(driveId));

    //

}

