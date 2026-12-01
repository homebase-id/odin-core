using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Odin.Core.Time;

namespace Odin.Core.Storage.Database.Identity.Table;

#nullable enable

public sealed record DrivesPage(List<DrivesRecord> Records, UnixTimeUtc? NextCursor, long NextRowId);

public class TableDrivesCached(TableDrives table, IIdentityTransactionalCacheFactory cacheFactory) :
    AbstractTableCaching(cacheFactory, table.GetType().Name, RootInvalidationTag)
{
    public const string RootInvalidationTag = nameof(TableDrives);

    //

    private string GetDriveIdCacheKey(Guid driveId)
    {
        return "driveId:" + driveId;
    }

    //

    private string GetDriveTypeCacheKey(Guid driveType)
    {
        return "driveType:" + driveType;
    }

    //

    private string GetDriveListCacheKey(int count, Int64? cursor)
    {
        return "count:" + count + ":cursor:" + (cursor?.ToString() ?? "");
    }

    //

    private string GetTargetDriveCacheKey(Guid driveAlias, Guid driveType)
    {
        return "driveAlias:" + driveAlias + ":driveType:" + driveType;
    }

    //

    private string GetCountCacheKey()
    {
        return "count";
    }

    //

    public async Task<DrivesRecord?> GetAsync(Guid driveId, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(
            GetDriveIdCacheKey(driveId),
            _ => table.GetAsync(driveId),
            ttl ?? DefaultTtl);
        return result;
    }

    public async Task<DrivesRecord?> GetDriveDirectAsync(Guid driveId)
    {
        return await table.GetAsync(driveId);
    }
    
    //

    public async Task<List<DrivesRecord>> GetDrivesByTypeAsync(Guid driveType, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetListAsync(
            GetDriveTypeCacheKey(driveType),
            _ => table.GetDrivesByTypeAsync(driveType),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    public Task<int> InsertAsync(DrivesRecord item) =>
        WriteAsync(() => table.InsertAsync(item), InvalidateAllAsync);

    //

    public Task<bool> TryInsertAsync(DrivesRecord item) =>
        TryWriteAsync(() => table.TryInsertAsync(item), InvalidateAllAsync);

    //

    public Task<int> DeleteAsync(Guid driveId) =>
        WriteAsync(() => table.DeleteAsync(driveId), InvalidateAllAsync);

    //

    public Task<int> UpsertAsync(DrivesRecord item) =>
        WriteAsync(() => table.UpsertAsync(item), InvalidateAllAsync);

    //

    public async Task<DrivesPage> GetList(int count, Int64? inCursor,
        TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetAsync(
            GetDriveListCacheKey(count, inCursor),
            async _ =>
            {
                var (records, nextCursor, nextRowId) = await table.GetList(count, inCursor);
                return new DrivesPage(records, nextCursor, nextRowId);
            },
            ttl ?? DefaultTtl);
    }

    //

    public async Task<DrivesRecord?> GetByTargetDriveAsync(Guid driveAlias, Guid driveType, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(
            GetTargetDriveCacheKey(driveAlias, driveType),
            _ => table.GetByTargetDriveAsync(driveAlias, driveType),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task<int> GetCountAsync(TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(
            GetCountCacheKey(),
            _ => table.GetCountAsync(),
            ttl ?? DefaultTtl);
        return result;
    }

    //
}