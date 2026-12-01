using System;
using System.Runtime.CompilerServices;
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
    /// A single-statement write and the cache removes it needs. Outside a transaction the statement commits by itself, and
    /// other connections can see it before it returns (on SQLite a WAL checkpoint can run inside it), so the removes run
    /// before it as well as after (#2226). Inside one, <see cref="TransactionalCache.InvalidateAsync"/> runs them before
    /// COMMIT and after. A write that throws changed nothing, and gets no removes after it.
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

    /// <summary>
    /// A table write that opens its own transaction, and the cache removes it needs. Removes before it would come before
    /// its BEGIN, which on Postgres waits for the identity's write lock, and the write commits before it returns: so it
    /// runs stacked in a transaction opened here, which it joins, and <see cref="TransactionalCache.InvalidateAsync"/>
    /// runs the removes right before that COMMIT and after it (#2226). That costs nothing the write didn't already pay.
    /// A write that throws registers no removes: in the transaction opened here it rolls back; stacked in a caller's,
    /// the caller's transaction decides.
    /// </summary>
    protected Task<T> WriteInTransactionAsync<T>(
        Func<Task<T>> write,
        Func<Task> invalidate,
        [CallerFilePath] string? filePath = null,
        [CallerLineNumber] int lineNumber = 0) =>
        Cache.InTransactionAsync(async () =>
        {
            var result = await write();
            await invalidate();
            return result;
        }, filePath, lineNumber);

    /// <inheritdoc cref="WriteInTransactionAsync{T}"/>
    protected Task WriteInTransactionAsync(
        Func<Task> write,
        Func<Task> invalidate,
        [CallerFilePath] string? filePath = null,
        [CallerLineNumber] int lineNumber = 0) =>
        WriteInTransactionAsync(async () =>
        {
            await write();
            return true;
        }, invalidate, filePath, lineNumber);
}
