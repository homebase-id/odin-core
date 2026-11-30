using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Odin.Core.Storage.Database.Identity.Table;

#nullable enable

public class TableAppGrantsCached(TableAppGrants table, IIdentityTransactionalCacheFactory cacheFactory) :
    AbstractTableCaching(cacheFactory, table.GetType().Name, table.GetType().Name)
{
    private const string CacheKeyAll = "all:all:all";

    //

    private static string GetCacheKey(AppGrantsRecord item)
    {
        return GetCacheKey(item.odinHashId, item.appId, item.circleId);
    }

    //

    private static string GetCacheKey(Guid? odinHashId, Guid? appId, Guid? circleId)
    {
        return odinHashId + ":" + appId + ":" + circleId;
    }

    //

    private Task InvalidateAsync(AppGrantsRecord item)
    {
        return InvalidateAsync(item.odinHashId, item.appId, item.circleId);
    }

    //

    private Task InvalidateAsync(Guid? odinHashId, Guid? appId, Guid? circleId)
    {
        return Cache.InvalidateAsync([
            Cache.CreateRemoveByKeyAction(GetCacheKey(odinHashId, null, null)),
            Cache.CreateRemoveByKeyAction(GetCacheKey(odinHashId, appId, circleId)),
            Cache.CreateRemoveByKeyAction(CacheKeyAll),
        ]);
    }

    //

    public async Task<int> InsertAsync(AppGrantsRecord item)
    {
        return await WriteAsync(() => table.InsertAsync(item), () => InvalidateAsync(item));
    }

    //

    public async Task<bool> TryInsertAsync(AppGrantsRecord item)
    {
        return await WriteAsync(() => table.TryInsertAsync(item), () => InvalidateAsync(item),
            result => result);
    }

    //

    public async Task<int> UpsertAsync(AppGrantsRecord item)
    {
        return await WriteAsync(() => table.UpsertAsync(item), () => InvalidateAsync(item));
    }

    //

    public async Task<List<AppGrantsRecord>> GetByOdinHashIdAsync(Guid odinHashId, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetListAsync(
            GetCacheKey(odinHashId, null, null),
            _ => table.GetByOdinHashIdAsync(odinHashId),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task<List<AppGrantsRecord>> GetAllAsync(TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetListAsync(
            CacheKeyAll,
            _ => table.GetAllAsync(),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task DeleteByIdentityAsync(Guid odinHashId)
    {
        // There's no easy way to invalidate all records for a specific identity,
        // so we'll have to invalidate all records instead.
        await WriteAsync(() => table.DeleteByIdentityAsync(odinHashId), Cache.InvalidateAllAsync);
    }

    //

}
