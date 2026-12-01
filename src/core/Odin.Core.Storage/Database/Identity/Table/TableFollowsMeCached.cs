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

    public Task<int> DeleteAsync(OdinId identity, Guid driveId) =>
        WriteAsync(() => table.DeleteAsync(identity, driveId), InvalidateAllAsync);

    //

    public Task<int> DeleteAndInsertManyAsync(OdinId identity, List<FollowsMeRecord> items) =>
        WriteInTransactionAsync(() => table.DeleteAndInsertManyAsync(identity, items), InvalidateAllAsync);

    //

    public Task<int> InsertAsync(FollowsMeRecord item) =>
        WriteAsync(() => table.InsertAsync(item), InvalidateAllAsync);

    //

    public Task<bool> TryInsertAsync(FollowsMeRecord item) =>
        TryWriteAsync(() => table.TryInsertAsync(item), InvalidateAllAsync);

    //

    public Task<int> UpsertAsync(FollowsMeRecord item) =>
        WriteAsync(() => table.UpsertAsync(item), InvalidateAllAsync);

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

    public Task<int> DeleteByDriveAsync(Guid driveId) =>
        WriteAsync(() => table.DeleteByDriveAsync(driveId), InvalidateAllAsync);

    //

    public Task<int> DeleteByIdentityAsync(OdinId identity) =>
        WriteInTransactionAsync(() => table.DeleteByIdentityAsync(identity), InvalidateAllAsync);

    //

    public Task<int> DeleteAndAddFollowerAsync(FollowsMeRecord record) =>
        WriteInTransactionAsync(() => table.DeleteAndAddFollowerAsync(record), InvalidateAllAsync);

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
