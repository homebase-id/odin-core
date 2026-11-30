using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Odin.Core.Identity;

namespace Odin.Core.Storage.Database.Identity.Table;

#nullable enable

public sealed record ImFollowingPage(List<string> Followers, string NextCursor);

public class TableImFollowingCached(TableImFollowing table, IIdentityTransactionalCacheFactory cacheFactory) :
    AbstractTableCaching(cacheFactory, table.GetType().Name, table.GetType().Name)
{
    // SEB:NOTE some advanced queries are used in this table, so instead of trying to remove specific keys,
    // we use Cache.InvalidateAllAsync() to clear the cache whenever data changes are made

    //

    private static string GetCacheKey(string domainName, Guid driveId)
    {
        return domainName + ":" + driveId;
    }

    //

    private static string GetCacheKey(OdinId identity)
    {
        return identity.DomainName;
    }

    //

    public async Task<int> InsertAsync(ImFollowingRecord item)
    {
        return await WriteAsync(() => table.InsertAsync(item), () => Cache.InvalidateAllAsync());
    }

    //

    public async Task<int> DeleteAsync(OdinId identity, Guid driveId)
    {
        return await WriteAsync(() => table.DeleteAsync(identity, driveId), () => Cache.InvalidateAllAsync());
    }

    //

    public async Task<List<ImFollowingRecord>> GetAsync(OdinId identity, TimeSpan? ttl = null)
    {
        var result =  await Cache.GetOrSetListAsync(
            GetCacheKey(identity),
            _ => table.GetAsync(identity),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task<int> DeleteByIdentityAsync(OdinId identity)
    {
        return await WriteAsync(() => table.DeleteByIdentityAsync(identity), () => Cache.InvalidateAllAsync());
    }

    //

    public async Task<ImFollowingPage> GetAllFollowersAsync(
        int count,
        string? inCursor,
        TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetAsync(
            "GetAllFollowers" + ":" + count + ":" + inCursor,
            async _ =>
            {
                var (followers, nextCursor) = await table.GetAllFollowersAsync(count, inCursor);
                return new ImFollowingPage(followers, nextCursor);
            },
            ttl ?? DefaultTtl);
    }

    //

    public async Task<ImFollowingPage> GetFollowersAsync(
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
                return new ImFollowingPage(followers, nextCursor);
            },
            ttl ?? DefaultTtl);
    }

    //

    // Not cached: one small query per page, and a page's identities make a poor cache key
    public Task<Dictionary<string, Odin.Core.Time.UnixTimeUtc>> GetFollowedAtAsync(IReadOnlyCollection<string> identities) =>
        table.GetFollowedAtAsync(identities);

}
