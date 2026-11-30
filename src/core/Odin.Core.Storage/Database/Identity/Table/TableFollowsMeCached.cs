using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Odin.Core.Identity;

namespace Odin.Core.Storage.Database.Identity.Table;

#nullable enable

public sealed record FollowsMePage(List<string> Followers, string NextCursor);

public class TableFollowsMeCached(TableFollowsMe table, IIdentityTransactionalCacheFactory cacheFactory) :
    AbstractTableCaching(cacheFactory, table.GetType().Name, table.GetType().Name)
{
    // SEB:NOTE some advanced queries are used in this table, so instead of trying to remove specific keys,
    // we use Cache.InvalidateAllAsync() to clear the cache whenever data changes are made

    //

    private static string GetCacheKey(OdinId identity)
    {
        return identity.DomainName;
    }

    //

    public async Task<int> DeleteAsync(OdinId identity, Guid driveId)
    {
        return await WriteAsync(() => table.DeleteAsync(identity, driveId), () => Cache.InvalidateAllAsync());
    }

    //

    public async Task<int> DeleteAndInsertManyAsync(OdinId identity, List<FollowsMeRecord> items)
    {
        return await WriteAsync(() => table.DeleteAndInsertManyAsync(identity, items), () => Cache.InvalidateAllAsync());
    }

    //

    public async Task<int> InsertAsync(FollowsMeRecord item)
    {
        return await WriteAsync(() => table.InsertAsync(item), () => Cache.InvalidateAllAsync());
    }

    //

    public async Task<bool> TryInsertAsync(FollowsMeRecord item)
    {
        return await WriteAsync(() => table.TryInsertAsync(item), Cache.InvalidateAllAsync, result => result);
    }

    //

    public async Task<int> UpsertAsync(FollowsMeRecord item)
    {
        return await WriteAsync(() => table.UpsertAsync(item), () => Cache.InvalidateAllAsync());
    }

    //

    public async Task<List<FollowsMeRecord>> GetAsync(OdinId identity, TimeSpan? ttl = null)
    {
        var result =  await Cache.GetOrSetListAsync(
            GetCacheKey(identity),
            _ => table.GetAsync(identity),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task<int> DeleteByDriveAsync(Guid driveId)
    {
        return await WriteAsync(() => table.DeleteByDriveAsync(driveId), () => Cache.InvalidateAllAsync());
    }

    //

    public async Task<int> DeleteByIdentityAsync(OdinId identity)
    {
        return await WriteAsync(() => table.DeleteByIdentityAsync(identity), () => Cache.InvalidateAllAsync());
    }

    //

    public async Task<int> DeleteAndAddFollowerAsync(FollowsMeRecord record)
    {
        return await WriteAsync(() => table.DeleteAndAddFollowerAsync(record), () => Cache.InvalidateAllAsync());
    }

    //

    public async Task<FollowsMePage> GetAllFollowersAsync(
        int count,
        string? inCursor,
        TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetAsync(
            "GetAllFollowers" + ":" + count + ":" + inCursor,
            async _ =>
            {
                var (followers, nextCursor) = await table.GetAllFollowersAsync(count, inCursor);
                return new FollowsMePage(followers, nextCursor);
            },
            ttl ?? DefaultTtl);
    }

    //

    public async Task<FollowsMePage> GetFollowersAsync(
        int count,
        Guid driveId,
        string? inCursor,
        TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetAsync(
            "GetFollowers" + ":" + count + ":" + driveId + ":" + inCursor,
            async _ =>
            {
                var (followers, nextCursor) = await table.GetFollowersAsync(count, driveId, inCursor);
                return new FollowsMePage(followers, nextCursor);
            },
            ttl ?? DefaultTtl);
    }

    //

    // Not cached: one small query per page, and a page's identities make a poor cache key
    public Task<Dictionary<string, Odin.Core.Time.UnixTimeUtc>> GetFollowedAtAsync(IReadOnlyCollection<string> identities) =>
        table.GetFollowedAtAsync(identities);

}
