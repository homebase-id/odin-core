using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace Odin.Core.Storage.Cache;

#nullable enable

/// <summary>
/// The bytes an identity's header writes have written since the count began, each write its file's whole size, for its
/// storage quota: the quota guard adds the change since its last <c>SUM(byteCount)</c> to that sum, so it needn't sum
/// again (#2253). An over-count, never reset. Shaped like Redis INCRBY and GET; GetAsync answers null when the count
/// cannot be read.
/// </summary>
public interface IAddedBytesCounter
{
    ValueTask AddAsync(Guid identityId, long bytes);
    ValueTask<long?> GetAsync(Guid identityId);
}

//

/// <summary>
/// This node's count, for an identity whose writes all go through this node
/// </summary>
public sealed class InMemoryAddedBytesCounter : IAddedBytesCounter
{
    private readonly ConcurrentDictionary<Guid, StrongBox<long>> _counts = new();

    public ValueTask AddAsync(Guid identityId, long bytes)
    {
        Interlocked.Add(ref _counts.GetOrAdd(identityId, _ => new StrongBox<long>()).Value, bytes);
        return ValueTask.CompletedTask;
    }

    public ValueTask<long?> GetAsync(Guid identityId) =>
        ValueTask.FromResult<long?>(_counts.TryGetValue(identityId, out var count) ? Interlocked.Read(ref count.Value) : 0);
}

//

/// <summary>
/// One count in Redis for every node. An add is sent without waiting for Redis to answer (a header write would
/// otherwise wait a round trip after its commit), so one that fails is lost, which the identity's next sum makes up
/// for. A Redis error or timeout makes a read unknown. A count no write has added to for <see cref="KeyTtl"/> (a
/// deleted or moved identity's) expires; a quota guard that then finds it lower than its base sums again.
/// </summary>
public sealed class RedisAddedBytesCounter(IConnectionMultiplexer redis) : IAddedBytesCounter
{
    private static readonly TimeSpan KeyTtl = TimeSpan.FromDays(30);

    private static RedisKey Key(Guid identityId) => "odin:added-bytes:" + identityId;

    public ValueTask AddAsync(Guid identityId, long bytes)
    {
        try
        {
            var db = redis.GetDatabase();
            db.StringIncrement(Key(identityId), bytes, CommandFlags.FireAndForget);
            db.KeyExpire(Key(identityId), KeyTtl, CommandFlags.FireAndForget);
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            // Lost; see the class summary
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask<long?> GetAsync(Guid identityId)
    {
        try
        {
            return (long?)await redis.GetDatabase().StringGetAsync(Key(identityId)) ?? 0;
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            return null;
        }
    }
}
