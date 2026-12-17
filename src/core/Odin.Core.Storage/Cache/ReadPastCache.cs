using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Odin.Core.Storage.Cache;

#nullable enable

/// <summary>
/// While begun, the cached tables' reads in this flow go to the database and store nothing in the cache: for what must
/// see a change another node made before this node's caches have dropped their copies of it, or must not fill the cache
/// (the quota guard's total).  Writes and their removes are as ever.  A read a caller
/// makes through <see cref="OnceAsync{T}"/> is made once a scope, however often it is asked for.  Each scope begun is a
/// fresh one, reading again what one around it read; the outer is back when it ends.  A task started in a scope shares it
/// unless started without the execution context (<see cref="System.Threading.ExecutionContext.SuppressFlow"/>).
/// </summary>
public static class ReadPastCache
{
    private static readonly AsyncLocal<Reads?> Current = new();

    public static bool IsActive => Current.Value != null;

    public static IDisposable Begin()
    {
        var outer = Current.Value;
        Current.Value = new Reads();
        return new Scope(outer);
    }

    /// <summary>
    /// <paramref name="read"/>'s result, read once in the begun scope under <paramref name="key"/>; read each time outside
    /// one.  A read that fails isn't kept: the next caller reads again.
    /// </summary>
    public static async Task<T> OnceAsync<T>(string key, Func<Task<T>> read)
    {
        if (Current.Value is not { } reads)
        {
            return await read();
        }

        var once = reads.Results.GetOrAdd(key, _ => new Lazy<Task>(() => read()));
        try
        {
            return await (Task<T>)once.Value;
        }
        catch
        {
            reads.Results.TryRemove(new KeyValuePair<string, Lazy<Task>>(key, once));
            throw;
        }
    }

    private sealed class Reads
    {
        public ConcurrentDictionary<string, Lazy<Task>> Results { get; } = new();
    }

    private sealed class Scope(Reads? outer) : IDisposable
    {
        public void Dispose() => Current.Value = outer;
    }
}
