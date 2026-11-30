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
    /// A write and the cache removes it needs. Outside a transaction the write commits by itself, and other connections
    /// can see it before it returns (on SQLite a WAL checkpoint can run inside it), so the removes run before it as well
    /// as after (#2226). Inside one, <see cref="TransactionalCache.InvalidateAsync"/> runs them before COMMIT and after.
    /// The removes after it also run when the write throws, as part of a write of many rows may have committed.
    /// </summary>
    /// <param name="changed">When given and false for the result, nothing changed, and the removes after it are skipped</param>
    protected async Task<T> WriteAsync<T>(Func<Task<T>> write, Func<Task> invalidate, Func<T, bool>? changed = null)
    {
        if (!Cache.InDatabaseTransaction)
        {
            await invalidate();
        }

        var invalidateAfter = true;
        try
        {
            var result = await write();
            invalidateAfter = changed == null || changed(result);
            return result;
        }
        finally
        {
            if (invalidateAfter)
            {
                await invalidate();
            }
        }
    }

    /// <inheritdoc cref="WriteAsync{T}"/>
    protected Task WriteAsync(Func<Task> write, Func<Task> invalidate) =>
        WriteAsync(async () =>
        {
            await write();
            return true;
        }, invalidate);
}
