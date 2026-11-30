using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Odin.Core.Storage.Database.Identity.Table;

#nullable enable

public class TableKeyValueCached(TableKeyValue table, IIdentityTransactionalCacheFactory cacheFactory) :
    AbstractTableCaching(cacheFactory, table.GetType().Name, table.GetType().Name)
{
    //

    private static string GetCacheKey(byte[] key)
    {
        return key.ToHexString();
    }

    //

    private async Task InvalidateAsync(List<KeyValueRecord> items)
    {
        var keys = items.Select(i => i.key).Distinct();
        var actions = keys.Select(key => Cache.CreateRemoveByKeyAction(GetCacheKey(key))).ToList();
        await Cache.InvalidateAsync(actions);
    }

    //

    private async Task InvalidateAsync(byte[] key)
    {
        await Cache.InvalidateAsync([
            Cache.CreateRemoveByKeyAction(GetCacheKey(key)),
        ]);
    }

    //

    public async Task<KeyValueRecord?> GetAsync(byte[] key, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(GetCacheKey(key), _ => table.GetAsync(key), ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task<int> InsertAsync(KeyValueRecord item)
    {
        return await WriteAsync(() => table.InsertAsync(item), () => InvalidateAsync(item.key));
    }

    //

    public async Task<bool> TryInsertAsync(KeyValueRecord item)
    {
        return await WriteAsync(() => table.TryInsertAsync(item), () => InvalidateAsync(item.key),
            result => result);
    }

    //

    public async Task<int> UpsertAsync(KeyValueRecord item)
    {
        return await WriteAsync(() => table.UpsertAsync(item), () => InvalidateAsync(item.key));
    }

    //

    /// <summary>A compare-and-swap; see <see cref="TableKeyValue.UpdateIfUnchangedAsync"/>.</summary>
    public async Task<bool> UpdateIfUnchangedAsync(byte[] key, byte[] expectedData, byte[] data)
    {
        return await WriteAsync(() => table.UpdateIfUnchangedAsync(key, expectedData, data), () => InvalidateAsync(key),
            result => result);
    }

    public async Task<int> UpdateAsync(KeyValueRecord item)
    {
        return await WriteAsync(() => table.UpdateAsync(item), () => InvalidateAsync(item.key));
    }

    //

    public async Task<int> DeleteAsync(byte[] key)
    {
        return await WriteAsync(() => table.DeleteAsync(key), () => InvalidateAsync(key));
    }

    //

    public async Task<int> UpsertManyAsync(List<KeyValueRecord> items)
    {
        return await WriteAsync(() => table.UpsertManyAsync(items), () => InvalidateAsync(items));
    }

    //

}
