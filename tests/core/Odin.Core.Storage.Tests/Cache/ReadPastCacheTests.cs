using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core.Storage.Cache;

namespace Odin.Core.Storage.Tests.Cache;

public class ReadPastCacheTests
{
    [Test]
    public async Task AReadIsMadeOnceAScope_AndAFailedOneIsMadeAgain()
    {
        var reads = 0;
        using (ReadPastCache.Begin())
        {
            var failed = Assert.ThrowsAsync<InvalidOperationException>(() => ReadPastCache.OnceAsync<int>("key", () =>
            {
                reads++;
                throw new InvalidOperationException("the database is away");
            }));
            Assert.That(failed!.Message, Is.EqualTo("the database is away"));

            var again = await ReadPastCache.OnceAsync("key", () => Task.FromResult(++reads * 10));
            var kept = await ReadPastCache.OnceAsync("key", () => Task.FromResult(++reads * 100));
            Assert.That((again, kept, reads), Is.EqualTo((20, 20, 2)),
                "the failed read is made again, and its result then kept for the scope");
        }

        var outside = await ReadPastCache.OnceAsync("key", () => Task.FromResult(++reads));
        Assert.That((outside, reads, ReadPastCache.IsActive), Is.EqualTo((3, 3, false)), "outside a scope each read is made");
    }

    [Test]
    public async Task AScopeBegunInsideOne_AndATaskStartedWithoutTheFlow_DontSeeItsReads()
    {
        using (ReadPastCache.Begin())
        {
            var outer = await ReadPastCache.OnceAsync("key", () => Task.FromResult("outer"));

            string inner;
            using (ReadPastCache.Begin())
            {
                inner = await ReadPastCache.OnceAsync("key", () => Task.FromResult("inner"));
            }

            var outerAgain = await ReadPastCache.OnceAsync("key", () => Task.FromResult("read again"));

            Task<(bool Active, string Read)> detached;
            using (ExecutionContext.SuppressFlow())
            {
                detached = Task.Run(async () =>
                    (ReadPastCache.IsActive, await ReadPastCache.OnceAsync("key", () => Task.FromResult("detached"))));
            }

            var shared = await Task.Run(() => ReadPastCache.OnceAsync("key", () => Task.FromResult("shared read again")));

            Assert.That((outer, inner, outerAgain, await detached, shared),
                Is.EqualTo(("outer", "inner", "outer", (false, "detached"), "outer")),
                "a scope inside reads afresh and leaves the outer's reads; a task without the flow has no scope; one with it shares it");
        }
    }
}
