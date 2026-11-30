using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Odin.Core.Storage.Database.Identity.Table;

#nullable enable

public class TableCircleMemberCached(TableCircleMember table, IIdentityTransactionalCacheFactory cacheFactory) :
    AbstractTableCaching(cacheFactory, table.GetType().Name, table.GetType().Name)
{
    private const string CacheKeyAll = "all:all:all";

    //

    private static string GetCacheKey(Guid circleId, Guid memberId)
    {
        return circleId + ":" + memberId;
    }

    //

    private static string GetCircleCacheKey(Guid circleId)
    {
        return "circle:" + circleId;
    }

    //

    private static string GetMemberCacheKey(Guid memberId)
    {
        return "member:" + memberId;
    }

    //

    private Task InvalidateAsync(CircleMemberRecord item)
    {
        return InvalidateAsync(item.circleId, item.memberId);
    }

    //

    private async Task InvalidateAsync(Guid circleId, Guid memberId)
    {
        await Cache.InvalidateAsync([
            Cache.CreateRemoveByKeyAction(GetCacheKey(circleId, memberId)),
            Cache.CreateRemoveByKeyAction(GetCircleCacheKey(circleId)),
            Cache.CreateRemoveByKeyAction(GetMemberCacheKey(memberId)),
            Cache.CreateRemoveByKeyAction(CacheKeyAll)
        ]);
    }

    //

    public async Task<int> DeleteAsync(Guid circleId, Guid memberId)
    {
        return await WriteAsync(() => table.DeleteAsync(circleId, memberId), () => InvalidateAsync(circleId, memberId));
    }

    //

    public async Task<int> InsertAsync(CircleMemberRecord item)
    {
        return await WriteAsync(() => table.InsertAsync(item), () => InvalidateAsync(item));
    }

    //

    public async Task<int> UpsertAsync(CircleMemberRecord item)
    {
        return await WriteAsync(() => table.UpsertAsync(item), () => InvalidateAsync(item));
    }

    //

    /// <summary>Stores members' sealed copies of the circle key (<see cref="TableCircleMember.SetSealedShareKeysAsync"/>).</summary>
    public async Task<List<Guid>> SetSealedShareKeysAsync(Guid circleId,
        IReadOnlyCollection<(Guid MemberId, byte[] SealedShareKey)> copies, byte[] circleShareKey)
    {
        // Many members' rows, as the other many-row writes here do
        return await WriteAsync(() => table.SetSealedShareKeysAsync(circleId, copies, circleShareKey), () => Cache.InvalidateAllAsync());
    }

    //

    /// <summary>Clears every member's sealed copy in a circle (<see cref="TableCircleMember.ClearSealedShareKeysAsync"/>).</summary>
    public async Task<int> ClearSealedShareKeysAsync(Guid circleId)
    {
        // Every member's rows, as the other many-row writes here do
        return await WriteAsync(() => table.ClearSealedShareKeysAsync(circleId), () => Cache.InvalidateAllAsync());
    }

    //

    public async Task<CircleMemberRecord?> GetAsync(Guid circleId, Guid memberId, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetAsync(
            GetCacheKey(circleId, memberId),
            _ => table.GetAsync(circleId, memberId),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task<List<CircleMemberRecord>> GetCircleMembersAsync(Guid circleId, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetListAsync(
            GetCircleCacheKey(circleId),
            _ => table.GetCircleMembersAsync(circleId),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task<List<CircleMemberRecord>> GetMemberCirclesAndDataAsync(Guid memberId, TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetListAsync(
            GetMemberCacheKey(memberId),
            _ => table.GetMemberCirclesAndDataAsync(memberId),
            ttl ?? DefaultTtl);
        return result;
    }

    //

    public async Task UpsertCircleMembersAsync(List<CircleMemberRecord> circleMemberRecordList)
    {
        // SEB:NOTE We could iterate the list here and invalidate each item individually,
        // but that would probably be slow, so for now we just invalidate all.
        await WriteAsync(() => table.UpsertCircleMembersAsync(circleMemberRecordList), Cache.InvalidateAllAsync);
    }

    //

    public async Task RemoveCircleMembersAsync(Guid circleId, List<Guid> members)
    {
        // SEB:NOTE We could iterate the list here and invalidate each item individually,
        // but that would probably be slow, so for now we just invalidate all.
        await WriteAsync(() => table.RemoveCircleMembersAsync(circleId, members), Cache.InvalidateAllAsync);
    }

    //

    public async Task DeleteMembersFromAllCirclesAsync(List<Guid> members)
    {
        // SEB:NOTE We could iterate the list here and invalidate each item individually,
        // but that would probably be slow, so for now we just invalidate all.
        await WriteAsync(() => table.DeleteMembersFromAllCirclesAsync(members), Cache.InvalidateAllAsync);
    }

    //

    public async Task<List<CircleMemberRecord>> GetAllCirclesAsync(TimeSpan? ttl = null)
    {
        var result = await Cache.GetOrSetListAsync(
            CacheKeyAll,
            _ => table.GetAllCirclesAsync(),
            ttl ?? DefaultTtl);
        return result;
    }

    //

}