using System;
using System.Threading.Tasks;

namespace Odin.Core.Storage.Database;

#nullable enable

//
// Cache-aside/invalidate-only pattern used below.
// This means that if there is a cache miss, we go to the database,
// and we only update the cache when we have a new/updated item.
// If an item is deleted or updated, we invalidate
// (aka remove) the cache entry.
//

public abstract class AbstractTableCaching(ITransactionalCacheFactory cacheFactory, string keyPrefix, string rootInvalidationTag)
{
    protected static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(2);
    protected const long DefaultEntrySize = TransactionalCache.DefaultEntrySize;
    protected readonly TransactionalCache Cache = cacheFactory.Create(keyPrefix, rootInvalidationTag);

    public long Hits => Cache.Hits;
    public long Misses => Cache.Misses;
    public bool InDatabaseTransaction => Cache.InDatabaseTransaction;

    public Task InvalidateAllAsync()
    {
        return Cache.InvalidateAllAsync();
    }

    /// <summary>
    /// A write and the cache removes it needs, in a transaction: stacked in the caller's, or one of its own. So
    /// <see cref="TransactionalCache.InvalidateAsync"/> runs the removes before COMMIT as well as after it: other
    /// connections can see a commit before it returns (#2226). A write outside a transaction would commit by itself, its
    /// statement visible before any remove could run; and a table write that opens its own transaction would commit it
    /// before the removes were even registered. A write that throws rolls back, and leaves the cache as it was.
    /// </summary>
    protected Task<T> WriteAsync<T>(Func<Task<T>> write, Func<Task> invalidate) => WriteAsync(write, invalidate, changed: null);

    /// <inheritdoc cref="WriteAsync{T}(Func{Task{T}}, Func{Task})"/>
    protected Task WriteAsync(Func<Task> write, Func<Task> invalidate) =>
        WriteAsync(async () =>
        {
            await write();
            return true;
        }, invalidate);

    /// <summary>
    /// <see cref="WriteAsync{T}(Func{Task{T}}, Func{Task})"/> for a write that answers whether it wrote: when it didn't,
    /// the removes after it are skipped.
    /// </summary>
    protected Task<bool> TryWriteAsync(Func<Task<bool>> write, Func<Task> invalidate) =>
        WriteAsync(write, invalidate, changed: wrote => wrote);

    private Task<T> WriteAsync<T>(Func<Task<T>> write, Func<Task> invalidate, Func<T, bool>? changed) =>
        Cache.InTransactionAsync(async () =>
        {
            var result = await write();
            if (changed == null || changed(result))
            {
                await invalidate();
            }

            return result;
        });
}
