using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Odin.Core.Identity;

namespace Odin.Core.Storage.Database.Identity.Table;

#nullable enable

public sealed record ConnectionsPage(List<ConnectionsRecord> Records, string NextCursor);

public class TableConnectionsCached(TableConnections table, IIdentityTransactionalCacheFactory cacheFactory) :
    AbstractTableCaching(cacheFactory, table.GetType().Name, table.GetType().Name)
{
    private static readonly List<string> PagingByTags = ["PagingBy"];

    //

    private static string GetCacheKey(OdinId identity)
    {
        return identity.DomainName;
    }

    //

    private Task InvalidateAsync(ConnectionsRecord item)
    {
        return InvalidateAsync(item.identity);
    }

    //

    private Task InvalidateAsync(OdinId identity) =>
        Cache.InvalidateAsync([
            Cache.CreateRemoveByKeyAction(GetCacheKey(identity)),
            Cache.CreateRemoveByTagsAction(PagingByTags)
        ]);

    //

    public async Task<ConnectionsRecord?> GetAsync(OdinId identity, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(
            GetCacheKey(identity),
            _ => table.GetAsync(identity),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    public Task<int> InsertAsync(ConnectionsRecord item) =>
        WriteAsync(() => table.InsertAsync(item), () => InvalidateAsync(item));

    //

    public Task<int> UpsertAsync(ConnectionsRecord item) =>
        WriteAsync(() => table.UpsertAsync(item), () => InvalidateAsync(item));

    //

    public Task<int> UpdateAsync(ConnectionsRecord item) =>
        WriteAsync(() => table.UpdateAsync(item), () => InvalidateAsync(item));

    //

    public Task<int> DeleteAsync(OdinId identity) =>
        WriteAsync(() => table.DeleteAsync(identity), () => InvalidateAsync(identity));

    //

    public async Task<ConnectionsPage> PagingByIdentityAsync(
        int count,
        string? inCursor,
        TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetAsync(
            "PagingByIdentity" + ":" + count + ":" + inCursor,
            async _ =>
            {
                var (records, nextCursor) = await table.PagingByIdentityAsync(count, inCursor);
                return new ConnectionsPage(records, nextCursor);
            },
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            PagingByTags);
    }

    //

    public async Task<ConnectionsPage> PagingByIdentityAsync(
        int count,
        int status,
        string? inCursor,
        TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetAsync(
            "PagingByIdentity" + ":" + count + ":" + status + ":" + inCursor,
            async _ =>
            {
                var (records, nextCursor) = await table.PagingByIdentityAsync(count, status, inCursor);
                return new ConnectionsPage(records, nextCursor);
            },
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            PagingByTags);
    }

    //

    public async Task<ConnectionsPage> PagingByCreatedAsync(
        int count,
        int status,
        string? cursorString,
        TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetAsync(
            "PagingByCreated" + ":" + count + ":" + status + ":" + cursorString,
            async _ =>
            {
                var (records, nextCursor) = await table.PagingByCreatedAsync(count, status, cursorString);
                return new ConnectionsPage(records, nextCursor);
            },
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            PagingByTags);
    }

    //

    public async Task<ConnectionsPage> PagingByCreatedAsync(
        int count,
        string? cursorString,
        TimeSpan? ttl = null)
    {
        return await Cache.GetOrSetAsync(
            "PagingByCreated" + ":" + count + ":" + cursorString,
            async _ =>
            {
                var (records, nextCursor) = await table.PagingByCreatedAsync(count, cursorString);
                return new ConnectionsPage(records, nextCursor);
            },
            ttl ?? DefaultTtl,
            DefaultEntrySize,
            PagingByTags);
    }

    //

}
