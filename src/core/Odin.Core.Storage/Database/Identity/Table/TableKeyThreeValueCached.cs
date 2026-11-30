using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Odin.Core.Storage.Database.Identity.Table;

#nullable enable

public class TableKeyThreeValueCached(TableKeyThreeValue table, IIdentityTransactionalCacheFactory cacheFactory) :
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

    private static string GetCacheKey3(byte[] key3)
    {
        return "key3:" + key3.ToHexString();
    }

    //

    private static string GetCacheKey23(byte[] key2, byte[] key3)
    {
        return "key2:" + key2.ToHexString() + ":key3:" + key3.ToHexString();
    }

    //

    public async Task<KeyThreeValueRecord?> GetAsync(byte[] key1, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(GetCacheKey1(key1), _ => table.GetAsync(key1), ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task<List<byte[]>> GetByKeyTwoAsync(byte[] key2, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetListAsync(GetCacheKey2(key2), _ => table.GetByKeyTwoAsync(key2), ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task<List<byte[]>> GetByKeyThreeAsync(byte[] key3, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetListAsync(GetCacheKey3(key3), _ => table.GetByKeyThreeAsync(key3), ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task<List<KeyThreeValueRecord>> GetByKeyTwoThreeAsync(byte[] key2, byte[] key3, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetListAsync(GetCacheKey23(key2, key3), _ => table.GetByKeyTwoThreeAsync(key2, key3), ttl ?? DefaultTtl);
        return result;
    }

    //

    public Task<int> UpsertAsync(KeyThreeValueRecord item) =>
        WriteAsync(() => table.UpsertAsync(item), InvalidateAllAsync);

    //

    public Task<int> InsertAsync(KeyThreeValueRecord item) =>
        WriteAsync(() => table.InsertAsync(item), InvalidateAllAsync);

    //


    public Task<int> DeleteAsync(byte[] key1) =>
        WriteAsync(() => table.DeleteAsync(key1), InvalidateAllAsync);

    //

    public Task<int> UpdateAsync(KeyThreeValueRecord item) =>
        WriteAsync(() => table.UpdateAsync(item), InvalidateAllAsync);

    //

}
