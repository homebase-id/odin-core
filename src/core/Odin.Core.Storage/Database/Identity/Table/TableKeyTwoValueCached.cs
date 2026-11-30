using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Odin.Core.Storage.Database.Identity.Table;

#nullable enable

public class TableKeyTwoValueCached(TableKeyTwoValue table, IIdentityTransactionalCacheFactory cacheFactory) :
    AbstractTableCaching(cacheFactory, table.GetType().Name, table.GetType().Name)
{
    // SEB:NOTE some funky cache keys here. We'll invalidate everything on any change. Might be worth refining later.

    private static string GetCacheKey1(byte[] key1)
    {
        return "key1:" + key1.ToHexString();
    }

    //

    private static string GetCacheKey2(byte[] key2)
    {
        return "key2:" + key2.ToHexString();
    }

    //

    public async Task<List<KeyTwoValueRecord>> GetByKeyTwoAsync(byte[] key2, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetListAsync(GetCacheKey2(key2), _ => table.GetByKeyTwoAsync(key2), ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task<KeyTwoValueRecord?> GetAsync(byte[] key1, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(GetCacheKey1(key1), _ => table.GetAsync(key1), ttl ?? DefaultTtl);
        return result;
    }

    //

    public Task<int> DeleteAsync(byte[] key1) =>
        WriteAsync(() => table.DeleteAsync(key1), InvalidateAllAsync);

    //

    public Task<int> InsertAsync(KeyTwoValueRecord item) =>
        WriteAsync(() => table.InsertAsync(item), InvalidateAllAsync);

    //

    public Task<int> UpsertAsync(KeyTwoValueRecord item) =>
        WriteAsync(() => table.UpsertAsync(item), InvalidateAllAsync);

    //

    public Task<int> UpdateAsync(KeyTwoValueRecord item) =>
        WriteAsync(() => table.UpdateAsync(item), InvalidateAllAsync);

    //

}
