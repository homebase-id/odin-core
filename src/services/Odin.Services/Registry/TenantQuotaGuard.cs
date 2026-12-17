using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Storage.Cache;
using Odin.Core.Time;
using Odin.Core.Util;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Services.Base;
using Odin.Services.Configuration;

#nullable enable

namespace Odin.Services.Registry;

/// <summary>
/// The identity's plan, what it gives, how much of it is used, and who to ask for more (docs/hosting-plans.md)
/// </summary>
/// <param name="Id">The plan on the identity's registration, a label; null when it has none</param>
/// <param name="PublicWebPresence">Whether the identity has a public home page</param>
/// <param name="HostingProvider">Who runs this host for its owners; null when the host names none</param>
public record IdentityPlan(string? Id, bool PublicWebPresence, StorageUsage Storage, HostingProviderInfo? HostingProvider);

/// <summary>
/// How much an identity stores, against its quota
/// </summary>
/// <param name="QuotaBytes">The identity's own quota, or the host's default when it has none</param>
/// <param name="IsOverQuota">Exactly what <see cref="TenantQuotaGuard"/> decides: at or over the quota, or set
/// <see cref="TenantStatus.OutOfQuota"/> by an admin</param>
public record StorageUsage(long UsedBytes, long QuotaBytes, bool IsOverQuota);

/// <summary>
/// The hosting provider, for owners: whom they are sent to for a bigger plan
/// </summary>
/// <param name="UpgradeUrl">Its upgrade page for this identity, ready to open (?id=&amp;host= added); null when it has none</param>
public record HostingProviderInfo(string DisplayName, string? UpgradeUrl);

/// <summary>
/// Refuses writes that add payload bytes while this identity is out of quota: set
/// <see cref="TenantStatus.OutOfQuota"/> by an admin, or storing at least its quota (its registration's, or the
/// host's default).
/// Everything else (headers, metadata, reactions, read receipts, deletes, outgoing sends) keeps working.
/// </summary>
/// <remarks>
/// Call it before reading any bytes, so the caller is refused rather than stored. Peers are told to
/// retry later and keep the item in their outbox; see the outbox retry-later handling.
///
/// A soft limit: an upload's size is not known until it has been read, so this asks "is the identity
/// already full", not "would this fit". An upload or two can go over. A copy's size is known, and costs its caller
/// nothing to send, so one that wouldn't fit is refused.
///
/// The usage is the identity's last <c>SUM(byteCount)</c> plus the sizes its header writes have written since
/// (<see cref="IAddedBytesCounter"/>), so an upload doesn't wait for the sum (#2253). That over-counts: an
/// overwrite adds its file's whole size, and a delete takes nothing off. So it sums when it has no sum (a cold
/// start without Redis, the cache flushed, or a week on); at once when only the count says out of quota, so the
/// over-count refuses no one; when the sum itself says out of quota and is <see cref="SumAgainAfter"/> old, so a full
/// identity's retries don't each run it; and for the plan (<see cref="GetPlanAsync"/>) whenever its sum is that
/// old, so freed space shows.
/// </remarks>
public class TenantQuotaGuard(
    IIdentityRegistry identityRegistry,
    TenantContext tenantContext,
    OdinConfiguration configuration,
    OdinIdentity identity,
    TableDriveMainIndexCached driveMainIndex,
    IAddedBytesCounter addedBytes,
    ITenantLevel2Cache<TenantQuotaGuard> cache)
{
    /// <summary>Where the <see cref="UsageSum"/> is kept in the tenant's cache; public for tests that set it</summary>
    public const string UsageKey = "usage";
    private static readonly TimeSpan UsageTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan UncountedUsageTtl = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SumAgainAfter = TimeSpan.FromMinutes(10);

    /// <param name="SumBytes">The identity's <c>SUM(byteCount)</c></param>
    /// <param name="AddedBeforeSum">The <see cref="IAddedBytesCounter"/> count read just before the sum; null when it
    /// couldn't be read, and then the sum is kept only <see cref="UncountedUsageTtl"/>, as the writes after it aren't added</param>
    public sealed record UsageSum(long SumBytes, long? AddedBeforeSum, UnixTimeUtc SummedAt);

    /// <summary>
    /// <paramref name="payload"/>, refused with a 400 (<see cref="OdinClientErrorCode.MaxContentLengthExceeded"/>) as
    /// soon as more than the host's largest payload is read from it (<see cref="OdinConfiguration.HostSection.MaxPayloadBytes"/>):
    /// the quota check asks only whether the identity is already full, so this bounds how far one payload goes past it.
    /// </summary>
    public Stream LimitPayload(Stream payload) => BoundedRead.Limit(payload, configuration.Host.MaxPayloadBytes);

    /// <summary>
    /// <paramref name="thumbnail"/>, refused the same way past the largest thumbnail
    /// (<see cref="Drives.DriveCore.Storage.ThumbnailDescriptor.MaxThumbnailSize"/>), which its descriptor is checked
    /// against only once it is stored.
    /// </summary>
    public Stream LimitThumbnail(Stream thumbnail) =>
        BoundedRead.Limit(thumbnail, Drives.DriveCore.Storage.ThumbnailDescriptor.MaxThumbnailSize);

    /// <param name="knownBytes">The size of what is to be added, refused if it doesn't fit; 0 when not known</param>
    public async Task AssertCanAddPayloadBytesAsync(long knownBytes = 0)
    {
        var registration = Registration();
        var quota = Quota(registration);

        // Read usage only when it can matter: not when the status already decides
        var used = registration?.Status == TenantStatus.OutOfQuota ? 0 : await UsedBytesAsync(sumAgainFrom: quota - knownBytes);
        if (IsOverQuota(registration, used, quota) || used > quota - knownBytes)
        {
            throw new OdinRetryLaterException(
                $"{tenantContext.HostOdinId.DomainName} is out of storage quota",
                HttpStatusCode.InsufficientStorage,
                TimeSpan.FromSeconds(TenantStatusRules.OutOfQuotaRetryAfterSeconds));
        }
    }

    public async Task<IdentityPlan> GetPlanAsync()
    {
        var registration = Registration();
        var quota = Quota(registration);

        // Shown to the owner and the hosting provider, so freed space must show: a sum SumAgainAfter old is taken
        // again under the quota too
        var used = await UsedBytesAsync(sumAgainFrom: 0);
        return new IdentityPlan(
            registration?.PlanId,
            registration?.EnablePublicWebPresence ?? false,
            new StorageUsage(used, quota, IsOverQuota(registration, used, quota)),
            configuration.HostingProvider.InfoFor(tenantContext.HostOdinId.DomainName, configuration.Registry.ProvisioningDomain));
    }

    // The one rule: set OutOfQuota by an admin, or storing at least the quota
    private static bool IsOverQuota(IdentityRegistration? registration, long used, long quota)
    {
        return registration?.Status == TenantStatus.OutOfQuota || used >= quota;
    }

    private long Quota(IdentityRegistration? registration) =>
        configuration.HostingProvider.QuotaFor(registration?.QuotaBytes);

    /// <param name="sumAgainFrom">The usage from which it may sum again</param>
    private async Task<long> UsedBytesAsync(long sumAgainFrom)
    {
        var cached = await cache.TryGetAsync<UsageSum>(UsageKey);
        if (!cached.HasValue)
        {
            return await SumAsync();
        }

        var sum = cached.Value;
        var used = await UsedSinceSumAsync(sum);
        if (used == null)
        {
            return await SumAsync();
        }

        if (used < sumAgainFrom)
        {
            return used.Value;
        }

        // Over only because of the count, which over-counts: sum now
        if (sum.SumBytes < sumAgainFrom)
        {
            return await SumAsync();
        }

        // Over by the sum itself: sum again only once it is SumAgainAfter old, so a full identity's retries don't
        // each run the sum
        if (UnixTimeUtc.Now() - sum.SummedAt < SumAgainAfter)
        {
            return used.Value;
        }

        return await SumAsync();
    }

    // The kept sum plus what the count added since; null when only a new sum can say
    private async Task<long?> UsedSinceSumAsync(UsageSum sum)
    {
        if (sum.AddedBeforeSum == null)
        {
            return sum.SumBytes;
        }

        var now = await addedBytes.GetAsync(identity.IdentityId);
        if (now == null)
        {
            // The count can't be read: the sum alone, while it's as young as one kept without its count
            return UnixTimeUtc.Now() - sum.SummedAt < UncountedUsageTtl ? sum.SumBytes : null;
        }

        if (now < sum.AddedBeforeSum)
        {
            return null; // the count went back (Redis lost it)
        }

        return sum.SumBytes + now - sum.AddedBeforeSum;
    }

    private async Task<long> SumAsync()
    {
        // The count before the sum: a write that commits between them is counted twice, never missed
        var before = await addedBytes.GetAsync(identity.IdentityId);
        long sumBytes;
        // Read from the database: the guard keeps its own total (#2253), so this doesn't fill the table's cache with a
        // total that a write in progress is about to change
        using (ReadPastCache.Begin())
        {
            sumBytes = await driveMainIndex.GetTotalSizeAllDrivesAsync();
        }

        await cache.SetAsync(UsageKey, new UsageSum(sumBytes, before, UnixTimeUtc.Now()),
            before.HasValue ? UsageTtl : UncountedUsageTtl);

        return sumBytes;
    }

    // The same in-memory lookup the multi-tenant middleware uses, so a status set on another node takes
    // effect here as soon as it has been announced
    private IdentityRegistration? Registration()
    {
        return identityRegistry.ResolveIdentityRegistration(tenantContext.HostOdinId.DomainName, out _);
    }
}
