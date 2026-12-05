#if RUN_REDIS_TESTS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using StackExchange.Redis;
using Testcontainers.Redis;
using ZiggyCreatures.Caching.Fusion;
using ZiggyCreatures.Caching.Fusion.Backplane.StackExchangeRedis;
using ZiggyCreatures.Caching.Fusion.Serialization.SystemTextJson;

namespace Odin.Core.Storage.Tests.Cache;

#nullable enable

/// <summary>
/// A node that holds a key in memory updates it from Redis when another node writes it, told so by the backplane.
/// FusionCache 2.1.0 did that with a blocking Redis read on the thread delivering the message: a burst of another
/// node's writes then tied up the thread pool until Redis's own replies had no thread to be read on, and every read
/// on that node timed out (an HA soak, 2026-12-05: 2,853 timeouts in four minutes on one node). From 2.2.0 the
/// update is async.  This pins that: the node's update makes no synchronous call to the distributed cache.
/// </summary>
public class BackplaneUpdateTests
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

    [Test]
    public async Task AnotherNodesWriteUpdatesThisNodesMemoryWithoutBlockingOnRedis()
    {
        var (nodeA, _) = StartNode();
        var (nodeB, redisOnB) = StartNode();

        await nodeA.SetAsync("key", "old");
        Assert.That(await nodeB.GetOrDefaultAsync<string>("key"), Is.EqualTo("old"), "node B holds the key in memory");
        await Task.Delay(50); // the next write's timestamp is later than the entry node B holds

        redisOnB.Reset();
        await nodeA.SetAsync("key", "new");

        var waited = Stopwatch.StartNew();
        while (redisOnB.AsyncGets == 0 && redisOnB.SyncCallCount == 0 && waited.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(20);
        }

        Assert.That(redisOnB.SyncCalls, Is.Empty, "node B blocked a thread on Redis while handling the backplane message");
        Assert.That(redisOnB.AsyncGets, Is.GreaterThan(0), "node B never read the key from Redis after node A's write");
        Assert.That(await nodeB.GetOrDefaultAsync<string>("key"), Is.EqualTo("new"));
    }

    // A node as AddCoreCacheServices makes one on Redis (L2 and backplane on one connection), with its L2 counted
    private (IFusionCache, CountingDistributedCache) StartNode()
    {
        var services = new ServiceCollection();
        var multiplexer = ConnectionMultiplexer.Connect(_redis.GetConnectionString());
        services.AddSingleton<IConnectionMultiplexer>(multiplexer);
        var counted = new CountingDistributedCache(new RedisCache(new RedisCacheOptions
        {
            ConnectionMultiplexerFactory = () => Task.FromResult<IConnectionMultiplexer>(multiplexer)
        }));

        services.AddFusionCache()
            .WithDefaultEntryOptions(new FusionCacheEntryOptions { Duration = TimeSpan.FromMinutes(10) })
            .WithSerializer(new FusionCacheSystemTextJsonSerializer())
            .WithDistributedCache(counted)
            .WithBackplane(new RedisBackplane(new RedisBackplaneOptions
            {
                ConnectionMultiplexerFactory = () => Task.FromResult<IConnectionMultiplexer>(multiplexer)
            }));

        var provider = services.BuildServiceProvider();
        _nodes.Add(provider);
        return (provider.GetRequiredService<IFusionCache>(), counted);
    }

    // Counts the async reads, and names every synchronous call
    private sealed class CountingDistributedCache(IDistributedCache inner) : IDistributedCache
    {
        private int _asyncGets;
        public int AsyncGets => Volatile.Read(ref _asyncGets);
        public List<string> SyncCalls { get; } = [];

        public int SyncCallCount
        {
            get { lock (SyncCalls) { return SyncCalls.Count; } }
        }

        public void Reset()
        {
            Volatile.Write(ref _asyncGets, 0);
            lock (SyncCalls) { SyncCalls.Clear(); }
        }

        private void Sync(string call)
        {
            lock (SyncCalls) { SyncCalls.Add(call); }
        }

        public byte[]? Get(string key)
        {
            Sync($"Get {key}");
            return inner.Get(key);
        }

        public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
        {
            Interlocked.Increment(ref _asyncGets);
            return await inner.GetAsync(key, token);
        }

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
        {
            Sync($"Set {key}");
            inner.Set(key, value, options);
        }

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) =>
            inner.SetAsync(key, value, options, token);

        public void Refresh(string key)
        {
            Sync($"Refresh {key}");
            inner.Refresh(key);
        }

        public Task RefreshAsync(string key, CancellationToken token = default) => inner.RefreshAsync(key, token);

        public void Remove(string key)
        {
            Sync($"Remove {key}");
            inner.Remove(key);
        }

        public Task RemoveAsync(string key, CancellationToken token = default) => inner.RemoveAsync(key, token);
    }
}
#endif
