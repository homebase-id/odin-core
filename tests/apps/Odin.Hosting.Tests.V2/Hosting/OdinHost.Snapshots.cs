#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.DependencyInjection;
using Odin.Core.Storage.Factory;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Registry;
using Odin.Services.Tenant.Container;
using Odin.Services.Peer.Incoming.Drive.Transfer;
using Odin.Services.LastSeen;
using ZiggyCreatures.Caching.Fusion;

namespace Odin.Hosting.Tests.V2.Hosting;

/// <summary>
/// Per-test reset machinery: snapshot identity DB once at fixture setup, restore before each test.
/// See <c>tests/apps/Odin.Hosting.Tests.V2/README.md</c> for the lifecycle overview.
/// </summary>
public sealed partial class OdinHost
{
    /// <summary>
    /// Force lazy tenant scope creation for each preconfigured identity by hitting an anonymous V2
    /// endpoint. After this returns the per-tenant identity DB file is guaranteed to exist on disk.
    /// </summary>
    public async Task EnsureTenantsMaterializedAsync()
    {
        using var client = Server.CreateClient();
        foreach (var identity in Identities)
        {
            var resp = await client.GetAsync($"https://{identity}/api/v2/health/ping");
            resp.EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// Capture each materialized tenant's identity DB to a sibling <c>.snap</c> file. Subsequent
    /// <see cref="ResetAsync"/> calls restore from these snapshots.
    /// </summary>
    /// <remarks>
    /// Clears each tenant's connection pool before snapshotting, so the warm-up's connections are
    /// not carried into the tests. The snapshot itself goes through SQLite's backup API and leaves
    /// the live database in WAL mode, as production runs it. We don't dispose the tenant scope
    /// itself: the multi-tenant middleware looks the scope up via <c>GetTenantScope</c> (which
    /// throws if absent) rather than recreating it, so disposing the scope would 500 every
    /// subsequent request.
    /// </remarks>
    public async Task TakeBaselineAsync()
    {
        _snapshots.Clear();
        var config = _host.Services.GetRequiredService<OdinConfiguration>();
        var registry = _host.Services.GetRequiredService<IIdentityRegistry>();
        var multitenant = _host.Services.GetRequiredService<IMultiTenantContainer>();

        foreach (var identity in Identities)
        {
            var registration = registry.ResolveIdentityRegistration(identity, out _);
            var paths = new TenantPathManager(config, registration.Id);
            var dbPath = paths.GetIdentityDatabasePath();
            if (!File.Exists(dbPath))
            {
                throw new InvalidOperationException(
                    $"Identity DB not found at {dbPath} — did EnsureTenantsMaterializedAsync run?");
            }

            await ClearTenantConnectionPoolAsync(multitenant, identity);

            var snapshot = new DbSnapshot(identity, dbPath);
            await snapshot.TakeAsync();
            _snapshots.Add(snapshot);

            // The payloads of files the warm-up wrote (a connection writes a keys file with one), so a test
            // doesn't start with files whose header names a payload that isn't there
            CopyDirectory(paths.PayloadsPath, BaselinePayloadsPath(paths));
        }
    }

    private static string BaselinePayloadsPath(TenantPathManager paths) =>
        Path.TrimEndingDirectorySeparator(paths.PayloadsPath) + ".baseline";

    /// <summary>
    /// Reset every snapshotted tenant to its baseline. For each snapshotted tenant: drain its
    /// connection pool, restore the snapshot into the live identity DB through SQLite (correct even
    /// if a request from the previous test still holds a connection), wipe the non-DB tenant
    /// directories (payloads / temp / inbox), put back the payloads the baseline had, and drain
    /// the tenant's <see cref="PeerInboxDriveQueue"/> channel. The tenant scope stays alive — the
    /// next request resolves a fresh connection from the now-empty pool against the restored file.
    /// Process-wide: the shared FusionCache singleton is cleared (every fixture has its own host,
    /// so this only affects this fixture).
    /// </summary>
    /// <remarks>
    /// <para><b>What this DOES reset:</b> identity DB, payload tree (to the baseline's), upload tree, inbox dir,
    /// <see cref="PeerInboxDriveQueue"/> channel, the entire FusionCache for this host and
    /// <see cref="LastSeenService"/>'s buffer of unsaved sightings (saved, then emptied),
    /// <see cref="TenantContext"/>'s cached <see cref="TenantSettings"/> (re-read from disk after
    /// the DB restore so settings flipped by a previous test don't leak across).</para>
    /// <para><b>What this does NOT reset</b> (and that you'd need to handle if a future test
    /// depends on it): any other <c>SingleInstance</c> tenant service in
    /// <c>TenantServices.ConfigureTenantServices</c> that buffers mutable state outside DB / cache —
    /// notably the two <c>SharedDeviceSocketCollection&lt;T&gt;</c> registries for app + peer-app
    /// notifications. The current suite doesn't open WebSockets; add a drain helper if/when one does.
    /// Also: the SYSTEM database. Only identity DBs are snapshotted, so rows written there survive a
    /// reset — <c>TableJobs</c> in particular, which every TTL'd upload and every scheduled
    /// notification writes to. A fixture that cares clears them itself; see
    /// <c>Ported/Notifications/ScheduledNotificationTests.ClearScheduledJobs</c>. Lift that into this
    /// method if a third fixture ever needs it — and note the counter has moved:
    /// <c>Ported/Admin/AdminControllerTest</c> is now a second fixture depending on system-DB
    /// survival, since its export job outlives the reset and the test deletes it as part of its own
    /// assertions.
    /// Also: <b>identity-registry state</b>. A tenant's <c>Enabled</c> and
    /// <c>EnablePublicWebPresence</c> flags are written to the registry, not to the identity DB, so
    /// toggling one survives a reset and leaks into every later test in the fixture. A fixture that
    /// toggles either restores it — see <c>Ported/Admin/AdminControllerTest</c>, which re-enables in
    /// a teardown so a mid-test failure cannot leave the tenant disabled.
    /// </para>
    /// <para><b>FusionCache clear scope:</b> <see cref="IFusionCache"/> is registered as a true
    /// singleton at the process container; tenant-keyed cache prefixes mean different tenants
    /// don't read each other's entries, but they all share the same underlying store. We rely on
    /// "every fixture has its own <see cref="OdinHost"/> with its own root container" so
    /// clearing-everything is confined to this fixture. A future where one host serves multiple
    /// unrelated test scenarios with selective resets would break that invariant; switch to
    /// per-prefix invalidation then.</para>
    /// </remarks>
    public async Task ResetAsync()
    {
        if (_snapshots.Count == 0)
        {
            return;
        }

        var config = _host.Services.GetRequiredService<OdinConfiguration>();
        var registry = _host.Services.GetRequiredService<IIdentityRegistry>();
        var multitenant = _host.Services.GetRequiredService<IMultiTenantContainer>();

        // Clear the process-wide FusionCache BEFORE re-reading tenant settings: the settings reload
        // below routes through TenantConfigService -> KeyValueCached -> FusionCache, and we want
        // the read to hit the restored on-disk state, not whatever the previous test left in cache.
        var fusionCache = _host.Services.GetService<IFusionCache>();
        if (fusionCache != null)
        {
            await fusionCache.ClearAsync();
        }

        // Last-seen reads through the cache just cleared, but throttles writes against its own buffer of
        // unsaved sightings. Save and empty that buffer too, or a request right after the reset is not recorded
        // where reads look.
        if (_host.Services.GetService<ILastSeenService>() is LastSeenService lastSeen)
        {
            await lastSeen.UpdateDatabaseAsync();
        }

        foreach (var snapshot in _snapshots)
        {
            await ClearTenantConnectionPoolAsync(multitenant, snapshot.Domain);
            await snapshot.RestoreAsync();

            var registration = registry.ResolveIdentityRegistration(snapshot.Domain, out _);
            var paths = new TenantPathManager(config, registration.Id);
            CopyDirectory(BaselinePayloadsPath(paths), paths.PayloadsPath);
            ResetDirectory(paths.UploadPath);
            ResetDirectory(paths.InboxPath);

            DrainPeerInboxDriveQueue(multitenant, snapshot.Domain);
            await RefreshTenantSettingsAsync(multitenant, snapshot.Domain);
        }
    }

    /// <summary>
    /// Re-read <see cref="TenantSettings"/> from the restored identity DB and push them into the
    /// tenant-scoped singleton <see cref="TenantContext"/>. <c>TenantContext._tenantSettings</c> is
    /// loaded once at tenant init and only mutated via in-process <c>UpdateSystemConfig</c> calls
    /// from <c>TenantConfigService</c>; nothing reads it back from disk after that. Without this
    /// reload, a test that flips <c>DisableAutoAcceptConnectionRequests</c> (or any other tenant
    /// setting) leaks the mutated value into the next test even though the DB restore wiped the
    /// on-disk row.
    /// </summary>
    private static async Task RefreshTenantSettingsAsync(IMultiTenantContainer multitenant, string domain)
    {
        var scope = multitenant.LookupTenantScope(domain);
        if (scope == null) return;
        if (!scope.TryResolve<TenantConfigService>(out var configService)) return;
        if (!scope.TryResolve<TenantContext>(out var tenantContext)) return;

        var settings = await configService.GetTenantSettingsAsync();
        tenantContext.UpdateSystemConfig(settings);
    }

    private static void DrainPeerInboxDriveQueue(IMultiTenantContainer multitenant, string domain)
    {
        var scope = multitenant.LookupTenantScope(domain);
        if (scope == null) return;
        if (!scope.TryResolve<PeerInboxDriveQueue>(out var queue)) return;
        while (queue.TryDequeue(out _))
        {
            // discard
        }
    }

    private static async Task ClearTenantConnectionPoolAsync(IMultiTenantContainer multitenant, string domain)
    {
        var scope = multitenant.LookupTenantScope(domain);
        if (scope == null)
        {
            return;
        }

        var pool = scope.Resolve<IDbConnectionPool>();
        await pool.ClearAllAsync();
    }

    /// <summary>Copies <paramref name="from"/> into <paramref name="to"/>, replacing what <paramref name="to"/> held</summary>
    private static void CopyDirectory(string from, string to)
    {
        ResetDirectory(to);
        if (string.IsNullOrEmpty(from) || !Directory.Exists(from))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

        private static void ResetDirectory(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
        Directory.CreateDirectory(path);
    }
}
