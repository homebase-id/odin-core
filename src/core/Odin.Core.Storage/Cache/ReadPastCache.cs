using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Odin.Core.Storage.Cache;

#nullable enable

/// <summary>
/// While begun, the cached tables' reads in this flow go to the database: for what must see a change another node made
/// before this node's caches have dropped their copies of it.  Writes and their removes are as ever.  A read a caller
/// makes through <see cref="OnceAsync{T}"/> is made once a scope, the outermost begun, however often it is asked for.
/// </summary>
public static class ReadPastCache
{
    private static readonly AsyncLocal<Reads?> Current = new();

    public static bool IsActive => Current.Value != null;

    public static IDisposable Begin()
    {
        if (Current.Value != null)
        {
            return NoScope.Instance;
        }

        Current.Value = new Reads();
        return new Scope();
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

    private sealed class Scope : IDisposable
    {
        public void Dispose() => Current.Value = null;
    }

    private sealed class NoScope : IDisposable
    {
        public static readonly NoScope Instance = new();

        public void Dispose()
        {
        }
    }
}
