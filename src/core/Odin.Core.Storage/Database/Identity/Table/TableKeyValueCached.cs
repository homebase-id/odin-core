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

    private Task InvalidateAsync(byte[] key) =>
        Cache.InvalidateAsync([
            Cache.CreateRemoveByKeyAction(GetCacheKey(key)),
        ]);

    //

    public async Task<KeyValueRecord?> GetAsync(byte[] key, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(GetCacheKey(key), _ => table.GetAsync(key), ttl ?? DefaultTtl);
        return result;
    }

    //

    public Task<int> InsertAsync(KeyValueRecord item) =>
        WriteAsync(() => table.InsertAsync(item), () => InvalidateAsync(item.key));

    //

    public Task<bool> TryInsertAsync(KeyValueRecord item) =>
        TryWriteAsync(() => table.TryInsertAsync(item), () => InvalidateAsync(item.key));

    //

    public Task<int> UpsertAsync(KeyValueRecord item) =>
        WriteAsync(() => table.UpsertAsync(item), () => InvalidateAsync(item.key));

    //

    /// <summary>A compare-and-swap; see <see cref="TableKeyValue.UpdateIfUnchangedAsync"/>.</summary>
    public Task<bool> UpdateIfUnchangedAsync(byte[] key, byte[] expectedData, byte[] data) =>
        TryWriteAsync(() => table.UpdateIfUnchangedAsync(key, expectedData, data), () => InvalidateAsync(key));

    public Task<int> UpdateAsync(KeyValueRecord item) =>
        WriteAsync(() => table.UpdateAsync(item), () => InvalidateAsync(item.key));

    //

    public Task<int> DeleteAsync(byte[] key) =>
        WriteAsync(() => table.DeleteAsync(key), () => InvalidateAsync(key));

    //

    public Task<int> UpsertManyAsync(List<KeyValueRecord> items) =>
        WriteInTransactionAsync(() => table.UpsertManyAsync(items), () => InvalidateAsync(items));

    //

}
