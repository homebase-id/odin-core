using System;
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
}
