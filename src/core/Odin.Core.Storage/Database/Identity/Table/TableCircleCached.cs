using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Odin.Core.Storage.Database.Identity.Table;

#nullable enable

public sealed record CirclePage(List<CircleRecord> Records, Guid? NextCursor);

public class TableCircleCached(TableCircle table, IIdentityTransactionalCacheFactory cacheFactory) :
    AbstractTableCaching(cacheFactory, table.GetType().Name, table.GetType().Name)
{
    private static readonly List<string> PagingByCircleIdTags = ["PagingByCircleId"];
    private const string CacheKeyAll = "GetAll";
    private static readonly List<string> ByGrantOnTags = ["ByGrantOn"];
    private static readonly List<string> ByAppSlugTags = ["ByAppSlug"];

    //

    private static string GetCacheKey(CircleRecord item)
    {
        return GetCacheKey(item.circleId);
    }

    //

    private static string GetCacheKey(Guid circleId)
    {
        return circleId.ToString();
    }

    //

    private Task InvalidateAsync(CircleRecord item)
    {
        return InvalidateAsync(item.circleId);
    }

    //

    private Task InvalidateAsync(Guid circleId)
    {
        return Cache.InvalidateAsync([
            Cache.CreateRemoveByKeyAction(GetCacheKey(circleId)),
            Cache.CreateRemoveByKeyAction(CacheKeyAll),
            Cache.CreateRemoveByTagsAction(ByGrantOnTags),
            Cache.CreateRemoveByTagsAction(ByAppSlugTags),
            Cache.CreateRemoveByTagsAction(PagingByCircleIdTags)
        ]);
    }

    //

    public async Task<CircleRecord?> GetAsync(Guid circleId, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(
            GetCacheKey(circleId),
            _ => table.GetAsync(circleId),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    public Task<int> InsertAsync(CircleRecord item) =>
        WriteAsync(() => table.InsertAsync(item), () => InvalidateAsync(item));

    //

    public Task<bool> TryInsertAsync(CircleRecord item) =>
        WriteAsync(() => table.TryInsertAsync(item), () => InvalidateAsync(item));

    //

    public Task<int> UpsertAsync(CircleRecord item) =>
        WriteAsync(() => table.UpsertAsync(item), () => InvalidateAsync(item));

    //

    /// <summary>Sets the circle's share key once (<see cref="TableCircle.SetShareKeyAsync"/>).</summary>
    public Task<int> SetShareKeyAsync(Guid circleId, byte[] appKeyLockedShareKey) =>
        WriteAsync(() => table.SetShareKeyAsync(circleId, appKeyLockedShareKey), () => InvalidateAsync(circleId));

    //

    /// <summary>Clears the circle's share key (<see cref="TableCircle.ClearShareKeyAsync"/>).</summary>
    public Task<int> ClearShareKeyAsync(Guid circleId) =>
        WriteAsync(() => table.ClearShareKeyAsync(circleId), () => InvalidateAsync(circleId));

    //

    public async Task<List<CircleRecord>> GetAllAsync(TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetListAsync(
            CacheKeyAll,
            _ => table.GetAllAsync(),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task<List<CircleRecord>> GetByGrantOnAsync(int grantOn, TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetListAsync(
            "ByGrantOn:" + grantOn,
            _ => table.GetByGrantOnAsync(grantOn),
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            ByGrantOnTags);
    }

    //

    /// <remarks>
    /// A miss is not cached: two devices creating the same slug at once each look it up first, and the
    /// loser must find the winner's row on the re-read rather than a remembered null.
    /// </remarks>
    public async Task<CircleRecord?> GetByAppSlugAsync(Guid appId, string circleSlug, TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetAsync(
            "ByAppSlug:" + appId + ":" + circleSlug,
            _ => table.GetByAppSlugAsync(appId, circleSlug),
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            ByAppSlugTags,
            storeIf: record => record != null);
    }

    //

    public Task<int> DeleteAsync(Guid circleId) =>
        WriteAsync(() => table.DeleteAsync(circleId), () => InvalidateAsync(circleId));

    //

    public async Task<CirclePage> PagingByCircleIdAsync(
        int count,
        Guid? inCursor,
        TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetAsync(
            "PagingByCreated" + ":" + count + ":" + inCursor,
            async _ =>
            {
                var (records, nextCursor) = await table.PagingByCircleIdAsync(count, inCursor);
                return new CirclePage(records, nextCursor);
            },
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            PagingByCircleIdTags);
    }

    //

}