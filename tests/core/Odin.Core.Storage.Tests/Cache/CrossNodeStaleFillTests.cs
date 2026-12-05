#if RUN_REDIS_TESTS
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Odin.Core.Storage.Cache;
using Odin.Test.Helpers;
using StackExchange.Redis;
using Testcontainers.Redis;
using ZiggyCreatures.Caching.Fusion;

namespace Odin.Core.Storage.Tests.Cache;

#nullable enable

/// <summary>
/// #1909 across nodes: node A misses and loads the old value; node B's write invalidates; then A's fill lands. B's
/// remove never passes through A's wrapper, so only a remove count shared in Redis can stop A from storing what B's
/// write replaced, in A's memory and in the Redis cache every node reads.  Also: how a node takes another node's write
/// from the backplane.
/// </summary>
public class CrossNodeStaleFillTests
{
    private RedisContainer _redis = null!;
    private readonly List<ServiceProvider> _nodes = [];

    [OneTimeSetUp]
    public async Task StartRedis()
    {
        _redis = new RedisBuilder("redis:latest").Build();
        await _redis.StartAsync();
    }

    [OneTimeTearDown]
    public async Task StopRedis()
    {
        await _redis.DisposeAsync();
    }

    [TearDown]
    public async Task StopNodes()
    {
        foreach (var node in _nodes)
        {
            await node.DisposeAsync();
        }
        _nodes.Clear();
    }

    // L1 too: its entries stay on the node, but FusionCache keeps tag expirations in Redis, so B's tag remove
    // reaches A's L1 entries without passing A's wrapper
    [TestCase(false)]
    [TestCase(true)]
    public async Task AFillOnOneNodeThatLoadedBeforeAnotherNodesRemoveDoesNotOutliveIt(bool level1)
    {
        var nodeA = StartNode(level1);
        var nodeB = StartNode(level1);
        List<string> tags = ["row"];

        var stored = "old";
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFill = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var slowReaderOnA = nodeA.GetOrSetAsync("key", async _ =>
        {
            var value = stored; // node A's database read, before the write below
            loaded.SetResult();
            await releaseFill.Task;
            return value;
        }, TimeSpan.FromHours(1), tags: tags);

        await loaded.Task;
        stored = "new"; // node B's write commits...
        await nodeB.RemoveByTagAsync(tags); // ...and invalidates, after A's read
        releaseFill.SetResult();
        Assert.That(await slowReaderOnA, Is.EqualTo("old"), "the slow reader itself still answers what it read");

        var onB = await nodeB.GetOrSetAsync("key", _ => Task.FromResult(stored), TimeSpan.FromHours(1), tags: tags);
        Assert.That(onB, Is.EqualTo("new"), "node B must not get what its own write replaced");
        var onA = await nodeA.GetOrSetAsync("key", _ => Task.FromResult(stored), TimeSpan.FromHours(1), tags: tags);
        Assert.That(onA, Is.EqualTo("new"), "node A must not keep what B's write replaced");
    }

    // When another node writes a key this node holds in memory, the backplane tells it to read the key from Redis.
    // FusionCache 2.1.0 read it synchronously on the thread delivering the message: a burst of writes starved the
    // thread pool, and every Redis call on the node timed out. 2.2.0 made it async.
    [Test]
    public async Task AnotherNodesWriteUpdatesThisNodesMemoryWithoutBlockingOnRedis()
    {
        var nodeA = StartNode().GetRequiredService<IFusionCache>();
        CountingDistributedCache redisOnB = null!;
        var nodeB = StartNode(redis => redisOnB = new CountingDistributedCache(redis)).GetRequiredService<IFusionCache>();

        await nodeA.SetAsync("key", "old");
        Assert.That(await nodeB.GetOrDefaultAsync<string>("key"), Is.EqualTo("old"), "node B holds the key in memory");
        await Task.Delay(50); // the next write's timestamp is later than the entry node B holds

        redisOnB.Reset();
        await nodeA.SetAsync("key", "new");
        await Poll.UntilAsync(() => Task.FromResult(redisOnB.AsyncGets > 0 || !redisOnB.SyncCalls.IsEmpty),
            TimeSpan.FromSeconds(10), () => "node B never read the key from Redis after node A's write");

        Assert.That(redisOnB.SyncCalls, Is.Empty, "node B blocked a thread on Redis while handling the backplane message");
        string? onB = null;
        await Poll.UntilAsync(async () => (onB = await nodeB.GetOrDefaultAsync<string>("key")) == "new",
            TimeSpan.FromSeconds(10), () => $"node B still reads {onB}");
    }

    // A node: its own FusionCache and memory cache, sharing the test's Redis for L2, the backplane and the count
    private ServiceProvider StartNode(Func<IDistributedCache, IDistributedCache>? wrapRedisCache = null)
    {
        var services = new ServiceCollection();
        var connection = _redis.GetConnectionString();
        services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(connection));
        services.AddCoreCacheServices(new CacheConfiguration
        {
            MemoryCacheSizeLimit = long.MaxValue,
            MemoryCacheCompactionPercentage = 0.25,
            Level2CacheType = Level2CacheType.Redis
        }, wrapRedisCache: wrapRedisCache);
        var provider = services.BuildServiceProvider();
        _nodes.Add(provider);
        return provider;
    }

    private IFusionCacheWrapper StartNode(bool level1)
    {
        var provider = StartNode();
        var fusion = provider.GetRequiredService<IFusionCache>();
        var removals = provider.GetRequiredService<IRemovalCounterFactory>();
        return level1
            ? new TenantLevel1Cache(new CacheKeyPrefix("tenant"), fusion, removals)
            : new TenantLevel2Cache(new CacheKeyPrefix("tenant"), fusion, removals);
    }

    // Counts the async reads, and names every synchronous call
    private sealed class CountingDistributedCache(IDistributedCache inner) : IDistributedCache
    {
        private int _asyncGets;
        public int AsyncGets => Volatile.Read(ref _asyncGets);
        public ConcurrentQueue<string> SyncCalls { get; } = new();

        public void Reset()
        {
            Volatile.Write(ref _asyncGets, 0);
            SyncCalls.Clear();
        }

        public byte[]? Get(string key)
        {
            SyncCalls.Enqueue($"Get {key}");
            return inner.Get(key);
        }

        public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
        {
            Interlocked.Increment(ref _asyncGets);
            return await inner.GetAsync(key, token);
        }

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
        {
            SyncCalls.Enqueue($"Set {key}");
            inner.Set(key, value, options);
        }

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) =>
            inner.SetAsync(key, value, options, token);

        public void Refresh(string key)
        {
            SyncCalls.Enqueue($"Refresh {key}");
            inner.Refresh(key);
        }

        public Task RefreshAsync(string key, CancellationToken token = default) => inner.RefreshAsync(key, token);

        public void Remove(string key)
        {
            SyncCalls.Enqueue($"Remove {key}");
            inner.Remove(key);
        }

        public Task RemoveAsync(string key, CancellationToken token = default) => inner.RemoveAsync(key, token);
    }
}
#endif
