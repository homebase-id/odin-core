using System;
using System.Threading;

namespace Odin.Core.Storage.Cache;

/// <summary>
/// While begun, the cached tables' reads in this flow go to the database: for what must see a change another node made
/// before this node's caches have dropped their copies of it.  Writes and their removes are as ever.
/// </summary>
public static class ReadPastCache
{
    private static readonly AsyncLocal<bool> Begun = new();

    public static bool IsActive => Begun.Value;

    public static IDisposable Begin()
    {
        var wasActive = Begun.Value;
        Begun.Value = true;
        return new Scope(wasActive);
    }

    private sealed class Scope(bool wasActive) : IDisposable
    {
        public void Dispose() => Begun.Value = wasActive;
    }
}
