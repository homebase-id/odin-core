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
    public bool ReadsPastCache => Cache.ReadsPastCache;

    public Task InvalidateAllAsync()
    {
        return Cache.InvalidateAllAsync();
    }

    /// <summary>
    /// A write and the cache removes it needs. Outside a transaction the write commits by itself (a statement, or a table
    /// write's own transaction), and other connections can see it before it returns (on SQLite a WAL checkpoint can run
    /// inside it), so the removes run before it as well as after (#2226); a fill in between still stores the old row
    /// until the removes after it (#2241). Inside one, <see cref="TransactionalCache.InvalidateAsync"/> runs them before
    /// COMMIT and after. A write that throws gets no removes after it.
    /// </summary>
    protected Task<T> WriteAsync<T>(Func<Task<T>> write, Func<Task> invalidate) => WriteAsync(write, invalidate, changed: null);

    /// <inheritdoc cref="WriteAsync{T}(Func{Task{T}}, Func{Task})"/>
    protected Task WriteAsync(Func<Task> write, Func<Task> invalidate) =>
        WriteAsync(async () =>
        {
            await write();
            return true;
        }, invalidate, changed: null);

    /// <summary>
    /// <see cref="WriteAsync{T}(Func{Task{T}}, Func{Task})"/> for a write that answers whether it wrote: when it didn't,
    /// there are no removes after it.
    /// </summary>
    protected Task<bool> TryWriteAsync(Func<Task<bool>> write, Func<Task> invalidate) =>
        WriteAsync(write, invalidate, changed: wrote => wrote);

    private async Task<T> WriteAsync<T>(Func<Task<T>> write, Func<Task> invalidate, Func<T, bool>? changed)
    {
        if (!Cache.InDatabaseTransaction)
        {
            await invalidate();
        }

        var result = await write();
        if (changed == null || changed(result))
        {
            await invalidate();
        }

        return result;
    }
}
