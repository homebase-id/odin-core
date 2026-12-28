#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Logging.Statistics.Serilog;
using Odin.Core.Identity;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Hosting;
using Odin.Services.Authentication.Owner;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Apps.Platform;
using Odin.Services.Base;
using Odin.Core.Cryptography.Crypto;
using Odin.Services.Configuration;
using Odin.Services.Configuration.VersionUpgrade;
using Odin.Services.JobManagement;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;
using Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox;
using Odin.Test.Helpers;
using Serilog.Events;

namespace Odin.Hosting.Tests.V2;

/// <summary>
/// Base fixture for fast V2 tests. Boots one in-process <see cref="OdinHost"/> per test class with
/// the identities declared by <see cref="HostIdentities"/>; tears it down once at the end. Every
/// <c>[Test]</c> starts against a freshly-restored identity DB and the baseline's payload tree
/// (see <see cref="OdinHost.ResetAsync"/>) — opt out with <see cref="ResetBetweenTests"/> for
/// pure-read fixtures. Fixtures run in parallel; <see cref="OdinHost"/> isolates per-host config
/// via in-memory providers, so different fixtures' data roots / preconfigured domains never collide.
/// </summary>
[Parallelizable(ParallelScope.Fixtures)]
public abstract class V2Fixture
{
    protected OdinHost Host { get; private set; } = null!;

    /// <summary>Identities this fixture needs preconfigured. Default is Frodo only.</summary>
    protected virtual string[] HostIdentities => [Identities.Frodo];

    /// <summary>
    /// When true (default), each <c>[Test]</c> starts against a freshly-restored copy of the
    /// identity DB and the baseline's payload tree — see <see cref="OdinHost.ResetAsync"/>. Opt out
    /// for fixtures that don't write state (e.g. smoke / ping tests) to skip the reset cost.
    /// </summary>
    protected virtual bool ResetBetweenTests => true;

    /// <summary>
    /// The identity <see cref="SetupCaller"/> / <see cref="SetupCallerWithOwner"/> act as when the
    /// test doesn't name one. Defaults to the first entry of <see cref="HostIdentities"/>.
    /// </summary>
    /// <remarks>
    /// Override this rather than reordering <see cref="HostIdentities"/>. Ordering carries no
    /// meaning of its own, and relying on it fails silently: the identities a fixture boots are
    /// structurally identical, so acting as the wrong one usually still passes while testing
    /// something other than what was intended.
    /// </remarks>
    protected virtual string PrimaryIdentity => HostIdentities[0];

    /// <summary>
    /// Configuration this fixture needs the host booted with, merged over the per-host defaults.
    /// Override for settings that must be in place before startup — e.g. a mail fixture turning on
    /// <c>Email:TenantMail:Enabled</c>. Prefer this over environment variables: fixtures run in
    /// parallel and env vars are process-wide, so one fixture's flag would leak into every other.
    /// List settings bind by index (<c>"Email:TenantMail:MxNodes:0"</c>), not the <c>__0</c> form.
    /// </summary>
    protected virtual IReadOnlyDictionary<string, string?> ConfigOverrides =>
        new Dictionary<string, string?>();

    /// <summary>
    /// Root-container registrations this fixture needs, applied after production's so they win.
    /// For standing in for a service that would reach outside the process; see
    /// <see cref="OdinHost.StartAsync"/>.
    /// </summary>
    protected virtual void ConfigureRootContainer(ContainerBuilder cb)
    {
    }

    [OneTimeSetUp]
    public async Task V2FixtureSetUp()
    {
        Host = await OdinHost.StartAsync(HostIdentities, ConfigOverrides, ConfigureRootContainer);
        if (ResetBetweenTests)
        {
            await Host.EnsureTenantsMaterializedAsync();
            await WarmTenantBaselineAsync();
            await Host.TakeBaselineAsync();
        }
    }

    /// <summary>
    /// Bake the per-identity baseline state into the host before snapshotting: log in as owner of
    /// each preconfigured identity (sets the password, required for snapshot baseline) and run the
    /// tenant initial-setup flow which creates system circles + system drives. The peer
    /// connection-request flow grants the <c>ConfirmedConnections</c> system circle on connect;
    /// without it, <c>CircleMembershipService.CreateCircleGrantListAsync</c> throws "Missing circle
    /// Id". Idempotent; override to add fixture-specific seed state before the snapshot is taken.
    /// </summary>
    /// <summary>
    /// When false, the baseline is taken against tenants that have never run initial setup — for a
    /// fixture whose system under test *is* that setup.
    /// </summary>
    /// <remarks>
    /// A flag rather than an override, because the owner login must happen either way: it sets the
    /// password <see cref="OdinHost.TakeBaselineAsync"/> needs, and a fixture that overrode
    /// <see cref="WarmTenantBaselineAsync"/> and dropped it got an obscure snapshot failure rather
    /// than a message. Three fixtures carried byte-identical overrides to express exactly this before
    /// the flag existed. Override the method itself only to add extra seed state.
    /// </remarks>
    protected virtual bool InitializeIdentities => true;

    /// <summary>
    /// When true, every identity of the fixture stands for one made before the Chat drive was created Private (#2418): its
    /// baseline has the Server Share Chat drive such an identity keeps, with the Chat circle and the Chat app's
    /// registration (<see cref="GiveTheChatDriveAnOlderIdentityHasAsync"/>).  For a fixture that uses the Chat drive as a
    /// Server Share drive, or the Chat circle or app as every identity had them from setup.
    /// </summary>
    /// <remarks>
    /// False by default: an identity made now has no Chat drive, circle or registration until its owner's browser makes
    /// the drive Private (<c>ZkOwnerSteps.CreateMissingDrivesAsync</c>).
    /// </remarks>
    protected virtual bool IdentitiesHaveAnOlderIdentitysChatDrive => false;

    protected virtual async Task WarmTenantBaselineAsync()
    {
        foreach (var identity in HostIdentities)
        {
            // The login is not optional: it sets the password the baseline snapshot requires.
            var owner = await LoginAsOwner(identity);

            if (!InitializeIdentities)
            {
                continue;
            }

            var resp = await owner.Admin.InitializeIdentity();
            if (!resp.IsSuccessStatusCode)
            {
                throw new System.InvalidOperationException(
                    $"InitializeIdentity failed for {identity}: {resp.StatusCode}");
            }

            if (IdentitiesHaveAnOlderIdentitysChatDrive)
            {
                await GiveTheChatDriveAnOlderIdentityHasAsync(owner);
            }
        }
    }

    /// <summary>
    /// When true (default), a test fails if the server logged an Error or Fatal during it, even when
    /// every explicit assertion passed — the invariant the V1 <c>WebScaffold</c> fixtures enforced via
    /// <c>AssertLogEvents</c>. It is what catches swallowed exceptions and error-level noise on paths
    /// the test itself never looks at.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Events bleed between fixtures under <c>ParallelScope.Fixtures</c>.</b> An earlier version of
    /// this note claimed otherwise, on the grounds that <c>LogEventMemoryStore</c> is registered
    /// <c>SingleInstance</c> per Autofac container so each <see cref="OdinHost"/> owns its own store.
    /// The registration is per-host, but the store a write lands in is not. Measured: running
    /// <c>Ported/Transit/AppTransitQueryTestsForPublicFiles</c> beside a fixture known to log the
    /// #1771 error reddens the *former* with the latter's text, ~1 run in 5, in tests that make no
    /// peer call at all — while each fixture alone is clean over 6 runs.
    /// </para>
    /// <para>
    /// Mechanism, inferred and not yet confirmed: <c>UseSerilog</c> in <c>Program.cs</c> does not pass
    /// <c>preserveStaticLogger</c>, so every host boot reassigns the process-wide
    /// <c>Serilog.Log.Logger</c> — and the last host to boot owns the sink that injected
    /// <c>ILogger&lt;T&gt;</c> writes reach. Tracked in #1775.
    /// </para>
    /// <para>
    /// What this does and does not cost. The invariant still catches real defects — it found #1770,
    /// #1771 and #1772 in tests whose own assertions all passed. What it cannot currently do is
    /// attribute an error to the fixture that caused it, which is why a toleration has to be added to
    /// every fixture that might run alongside a producer rather than only the producer itself, and
    /// why this looked like unfixable flakiness the first time it was tried.
    /// </para>
    /// <para>
    /// Override to opt out for a fixture that deliberately provokes errors, and say why.
    /// </para>
    /// </remarks>
    protected virtual bool AssertNoErrorLogEvents => true;

    /// <summary>
    /// Error-log substrings this fixture tolerates. Prefer this over turning
    /// <see cref="AssertNoErrorLogEvents"/> off: it keeps the invariant live for everything else the
    /// fixture does, and names exactly what is expected. Give each entry a comment saying why —
    /// "the behaviour under test" or the issue number, never "this was noisy".
    /// </summary>
    protected virtual IReadOnlyCollection<string> ToleratedErrorLogSubstrings => [];

    /// <summary>
    /// The outbox logs every delivery failure at Error before rescheduling it
    /// (<c>PeerOutboxProcessorBackgroundService.ProcessItem</c>). A fixture whose subject is a
    /// delivery that cannot succeed — an introduction to a recipient who has disabled them, a
    /// connection that fails verification — should list this in
    /// <see cref="ToleratedErrorLogSubstrings"/>.
    /// </summary>
    /// <remarks>
    /// Deliberately not tolerated globally. "A transfer failed" is real signal for the peer fixtures
    /// that expect delivery to succeed, and suppressing it everywhere would hide exactly the failures
    /// this invariant is meant to surface. Each fixture that provokes a failure opts in by name.
    /// </remarks>
    protected const string OutboxDeliveryFailureLogged =
        "An outbox worker did not handle the outbox processing exception";



    /// <summary>
    /// Hook for fixtures that expect specific errors: override to inspect the events and assert
    /// whatever is right for that fixture. Mirrors the V1 <c>SetAssertLogEventsAction</c> escape
    /// hatch. Only called when <see cref="AssertNoErrorLogEvents"/> is true. Most fixtures want
    /// <see cref="ToleratedErrorLogSubstrings"/> instead of overriding this.
    /// </summary>
    protected virtual void AssertLogEvents(Dictionary<LogEventLevel, List<LogEvent>> logEvents)
    {
        // Deliberately not LogEvents.AssertEvents: that asserts on a count and prints
        // "Expected: 0, But was: 1", which says a test logged an error but not which one or why.
        // The whole value of this invariant is that it fires on paths the test never looks at, so the
        // message has to carry the event. Two of the three product bugs it has found so far were
        // diagnosed straight out of this text.
        var errors = ErrorsIn(logEvents, LogEventLevel.Error)
            .Concat(ErrorsIn(logEvents, LogEventLevel.Fatal))
            .Where(NotTolerated)
            .ToList();

        if (errors.Count == 0)
        {
            return;
        }

        var rendered = string.Join("\n\n", errors.Select((evt, i) =>
            $"  [{i + 1}/{errors.Count}] {evt.Level}: {evt.RenderMessage()}" +
            (evt.Exception == null ? "" : $"\n      {evt.Exception.GetType().Name}: {evt.Exception.Message}")));

        Assert.Fail(
            $"The server logged {errors.Count} error-level event(s) during this test.\n{rendered}\n\n" +
            "If an error here is the behaviour under test, add its text to ToleratedErrorLogSubstrings " +
            "with a reason. Turn AssertNoErrorLogEvents off only if the whole fixture is about error paths.");

        static IEnumerable<LogEvent> ErrorsIn(Dictionary<LogEventLevel, List<LogEvent>> events, LogEventLevel level)
            => events.TryGetValue(level, out var found) ? found : [];

        bool NotTolerated(LogEvent evt)
        {
            if (ToleratedErrorLogSubstrings.Count == 0)
            {
                return true;
            }

            var text = evt.RenderMessage() + " " + (evt.Exception?.Message ?? "");
            return !ToleratedErrorLogSubstrings.Any(text.Contains);
        }
    }

    private readonly List<(string MessagePrefix, int Count)> _expectedErrorLogEvents = [];

    /// <summary>
    /// Declares that this test logs exactly <paramref name="count"/> Error events whose rendered
    /// message starts with <paramref name="messagePrefix"/>. At teardown that count is asserted, and
    /// the matching events are left out of the no-errors check. Unlike
    /// <see cref="ToleratedErrorLogSubstrings"/>, it is per test and positive: the error has to happen,
    /// and only in the test that declared it. Mirrors the V1 <c>SetAssertLogEventsAction</c> shape
    /// "exactly one Error starting …".
    /// </summary>
    protected void ExpectErrorLogEvent(string messagePrefix, int count = 1)
    {
        _expectedErrorLogEvents.Add((messagePrefix, count));
    }

    [SetUp]
    public async Task V2FixturePerTestSetUp()
    {
        _expectedErrorLogEvents.Clear();

        if (ResetBetweenTests && Host != null)
        {
            await Host.ResetAsync();
        }

        // Clear AFTER the reset — restoring the DB and the payload tree can itself log.
        // One host serves the whole fixture, so without this an error in test #1 fails test #2.
        LogStore?.Clear();
    }

    [TearDown]
    public void V2FixturePerTestTearDown()
    {
        if (LogStore == null)
        {
            return;
        }

        var logEvents = LogStore.GetLogEvents();
        foreach (var (messagePrefix, count) in _expectedErrorLogEvents)
        {
            var expected = logEvents.TryGetValue(LogEventLevel.Error, out var errors)
                ? errors.Where(e => e.RenderMessage().StartsWith(messagePrefix)).ToList()
                : [];
            Assert.That(expected, Has.Count.EqualTo(count), $"Error log events starting '{messagePrefix}'");
            errors?.RemoveAll(expected.Contains);
        }

        if (!AssertNoErrorLogEvents)
        {
            return;
        }

        AssertLogEvents(logEvents);
    }

    private ILogEventMemoryStore? LogStore =>
        Host?.Server.Services.GetService<ILogEventMemoryStore>();

    [OneTimeTearDown]
    public async Task V2FixtureTearDown()
    {
        if (Host != null)
        {
            await Host.DisposeAsync();
        }
    }

    /// <summary>
    /// Performs the owner login dance and returns a session bundling the issued token, shared secret,
    /// a configured API factory, and ready-to-use V2 client wrappers.
    /// </summary>
    protected Task<OwnerSession> LoginAsOwner(string identity) => OwnerSession.LoginAsync(Host, identity);

    /// <summary>Logs in as <see cref="PrimaryIdentity"/> — the common case for single-identity fixtures.</summary>
    protected Task<OwnerSession> LoginAsOwner() => LoginAsOwner(PrimaryIdentity);

    /// <summary>Frodo logged in, with the zero-knowledge keys made as his first login since plan A makes them.</summary>
    protected async Task<(OwnerSession Owner, byte[] ZkMasterKey)> ZeroKnowledgeFrodoAsync()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var (zkMasterKey, _, _) = await ZeroKnowledge.ZkOwnerSteps.MakeZeroKnowledgeAsync(frodo, Auth.OwnerLogin.DefaultPassword);
        return (frodo, zkMasterKey);
    }

    /// <summary>
    /// Changes <paramref name="owner"/>'s row of client registration <paramref name="tokenId"/>, then forgets the cached
    /// contexts so the next request reads the row again: standing months on without a clock to fake.
    /// </summary>
    protected static async Task ChangeClientRegistrationRowAsync(OwnerSession owner, Guid tokenId,
        Action<ClientRegistrationsRecord> change)
    {
        var tenant = owner.Host.GetTenantScope(owner.Identity.DomainName);
        await using (var scope = tenant.BeginLifetimeScope())
        {
            var table = scope.Resolve<TableClientRegistrations>();
            var row = await table.GetAsync(tokenId);
            Assert.That(row, Is.Not.Null, $"precondition: token {tokenId} has a row in the client-registrations table");
            change(row!);
            await table.UpsertAsync(row!);
        }

        await tenant.Resolve<OdinContextCache>().ResetAsync();
    }

    /// <summary>
    /// Puts <paramref name="peer"/> back to unreviewed on <paramref name="owner"/>'s side.
    /// </summary>
    /// <remarks>
    /// Written to storage rather than through <c>review/clear</c>: the peer-flow setup puts the peer in a
    /// personal circle, which the clear refuses by design.  A storage write bypasses the cache reset the real
    /// clear does, so the cache is reset here.
    /// </remarks>
    protected async Task ClearReviewOnAsync(OwnerSession owner, OdinId peer)
    {
        var tenant = Host.GetTenantScope(owner.Identity.DomainName);
        var storage = tenant.Resolve<CircleNetworkStorage>();
        var connection = await storage.GetAsync(peer);
        Assert.That(connection?.Status, Is.EqualTo(ConnectionStatus.Connected), $"precondition: {owner.Identity} is connected to {peer}");
        await storage.UpdateReviewedAtAsync(peer, connection!.Status, null);

        var icr = await storage.GetAsync(peer);
        Assert.That(icr!.ReviewedAt, Is.Null, $"precondition: {peer} is unreviewed on {owner.Identity}");

        await tenant.Resolve<OdinContextCache>().ResetAsync();
    }

    /// <summary>
    /// One-liner for parameterized tests over <see cref="CallerSpec"/>: logs in as owner of
    /// <paramref name="ownerIdentity"/> (default: the fixture's first <see cref="HostIdentities"/>),
    /// creates the spec's <see cref="CallerSpec.TargetDrive"/>, then builds and returns the caller
    /// (Owner / App / Guest).
    /// </summary>
    protected async Task<IV2Caller> SetupCaller(CallerSpec spec, string? ownerIdentity = null)
    {
        var (caller, _) = await SetupCallerWithOwner(spec, ownerIdentity);
        return caller;
    }

    /// <summary>
    /// Variant of <see cref="SetupCaller"/> that also returns the owner session — useful when a test
    /// needs to validate post-call state via the owner's reader (e.g. the App/Guest caller wrote a
    /// file and we want to confirm it as owner) or when the test wants the owner to seed the drive
    /// with content the caller then reads.
    /// </summary>
    protected async Task<(IV2Caller Caller, OwnerSession Owner)> SetupCallerWithOwner(
        CallerSpec spec,
        string? ownerIdentity = null)
    {
        var owner = await LoginAsOwner(ownerIdentity ?? PrimaryIdentity);
        var d = spec.DriveSpec;
        await owner.Admin.EnsureDrive(d.Drive, d.Name, d.AllowAnonymousReads, d.OwnerOnly, d.AllowSubscriptions,
            d.Attributes);
        var caller = await spec.Build(owner);
        return (caller, owner);
    }

    /// <summary>
    /// The tenant's on-disk layout, for tests that check what a request left in storage
    /// </summary>
    protected Odin.Services.Drives.FileSystem.Base.TenantPathManager TenantPaths(OwnerSession owner) =>
        Host.GetTenantScope(owner.Identity.DomainName).Resolve<TenantContext>().TenantPathManager;

    /// <summary>
    /// Where <paramref name="owner"/>'s server stores the payload <paramref name="key"/> of a file, for a test that changes
    /// the bytes behind its back (the outbox sends them only when drained)
    /// </summary>
    protected async Task<string> StoredPayloadPathAsync(OwnerSession owner, TargetDrive drive, System.Guid fileId, string key)
    {
        var descriptor = (await owner.Drives.Reader.GetFileHeaderAsync(drive.Alias, fileId)).Content!
            .FileMetadata.Payloads.Single(p => p.Key == key);
        return TenantPaths(owner).GetPayloadDirectoryAndFileName(drive.Alias, fileId, key, descriptor.Uid);
    }

    /// <summary>How many items wait in <paramref name="owner"/>'s inbox for <paramref name="drive"/>.</summary>
    protected Task<int> InboxCountAsync(OwnerSession owner, TargetDrive drive) =>
        Host.GetTenantScope(owner.Identity.DomainName).Resolve<TableInbox>().GetReadyCountAsync(drive.Alias);

    /// <summary>
    /// <paramref name="sender"/>'s outbox item for <paramref name="fileId"/> and <paramref name="recipient"/>, which must be
    /// there: its state, and that state as the row stores it.
    /// </summary>
    protected async Task<(OutboxItemState State, string Stored)> OutboxItemAsync(OwnerSession sender, Guid driveId, Guid fileId,
        OdinId recipient)
    {
        var row = await Host.GetTenantScope(sender.Identity.DomainName).Resolve<TableOutbox>()
            .GetAsync(driveId, fileId, recipient.DomainName);
        Assert.That(row, Is.Not.Null, $"no outbox item for {recipient}");
        var stored = row.value.ToStringFromUtf8Bytes();
        return (OdinSystemSerializer.Deserialize<OutboxItemState>(stored)!, stored);
    }

    /// <summary>
    /// Every upload gets a global transit id now, so the file is made as an older one stored without one: its row's
    /// id is cleared in the table
    /// </summary>
    protected async Task DropGlobalTransitIdAsync(OwnerSession owner, TargetDrive drive, Guid fileId)
    {
        var row = await HeaderRowAsync(owner, drive.Alias, fileId);
        row.globalTransitId = null;
        await using var scope = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope();
        await scope.Resolve<TableDriveMainIndexCached>().RawUpdateAsync(row);

        var header = await owner.Drives.Reader.GetFileHeaderAsync(drive.Alias, fileId);
        Assert.That((header.StatusCode, header.Content?.FileMetadata.GlobalTransitId), Is.EqualTo((System.Net.HttpStatusCode.OK, (Guid?)null)),
            "precondition: the file has no global transit id");
    }

    /// <summary>The stored row of a file's header as it is now: for <see cref="ServeStaleHeaderRowAsync"/> after a later write</summary>
    protected async Task<DriveMainIndexRecord> HeaderRowAsync(OwnerSession owner, Guid driveId, Guid fileId)
    {
        await using var scope = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope();
        var row = await scope.Resolve<TableDriveMainIndexCached>().GetAsync(driveId, fileId);
        Assert.That(row, Is.Not.Null, $"precondition: file {fileId} has a row");
        return row!;
    }

    /// <summary>
    /// Makes <paramref name="owner"/>'s server read a file's header as <paramref name="staleRow"/>, an earlier row of it,
    /// until <see cref="ForgetCachedHeaderRowsAsync"/> or the file's next write: the stale cache entry a lost invalidation
    /// leaves (#2093), for a test of a write that must not build on one.  Call it after the write that made the row stale;
    /// it forgets the rows already cached first, as a cached entry would be kept over the stale one.
    /// </summary>
    /// <remarks>
    /// Fills the entry the server's own read fills (<see cref="TableDriveMainIndexCached"/>: the table's prefix, the
    /// file's key, the drive's tag), through the cache's public get-or-set, so the server serves it as its own.  Checked:
    /// the server's read answers the stale row after.
    /// </remarks>
    protected Task ServeStaleHeaderRowAsync(OwnerSession owner, DriveMainIndexRecord staleRow) =>
        ServeStaleHeaderRowAsync(owner, staleRow.driveId, staleRow.fileId, staleRow);

    /// <summary>
    /// <see cref="ServeStaleHeaderRowAsync(OwnerSession, DriveMainIndexRecord)"/>, or with no row: a file read as missing.
    /// <paramref name="byItsOtherIdsToo"/> also serves the row for its unique id and global transit id, as lookups by them
    /// would have cached it.
    /// </summary>
    protected async Task ServeStaleHeaderRowAsync(OwnerSession owner, Guid driveId, Guid fileId, DriveMainIndexRecord? staleRow,
        bool byItsOtherIdsToo = false)
    {
        if (byItsOtherIdsToo)
        {
            Assert.That(new[] { staleRow?.uniqueId, staleRow?.globalTransitId }, Has.None.Null,
                "byItsOtherIdsToo needs a row with a unique id and a global transit id");
        }

        List<string> keys = byItsOtherIdsToo
            ? [$"{driveId}:file:{fileId}", $"{driveId}:unique:{staleRow!.uniqueId}", $"{driveId}:globaltransit:{staleRow.globalTransitId}"]
            : [$"{driveId}:file:{fileId}"];
        await using var scope = await ServeCachedRowAsync(owner, driveId, keys, staleRow);
        var table = scope.Resolve<TableDriveMainIndexCached>();
        var served = await table.GetAsync(driveId, fileId);
        Assert.That(served?.hdrVersionTag, Is.EqualTo(staleRow?.hdrVersionTag),
            "precondition: the server reads the stale row (has the cache key of TableDriveMainIndexCached changed?)");
        if (byItsOtherIdsToo)
        {
            var byUniqueId = await table.GetByUniqueIdAsync(driveId, staleRow!.uniqueId!.Value);
            var byGlobalTransitId = await table.GetByGlobalTransitIdAsync(driveId, staleRow.globalTransitId!.Value);
            Assert.That((byUniqueId?.hdrVersionTag, byGlobalTransitId?.hdrVersionTag), Is.EqualTo((staleRow.hdrVersionTag, staleRow.hdrVersionTag)),
                "precondition: the server reads the stale row by its unique id and global transit id (have the cache keys changed?)");
        }
    }

    /// <summary>
    /// Makes <paramref name="owner"/>'s server remember "no such file" for <paramref name="globalTransitId"/>, the miss a
    /// lost or late remove leaves (#2323), as <see cref="ServeStaleHeaderRowAsync(OwnerSession, Guid, Guid, DriveMainIndexRecord?)"/>
    /// does by file id; and for <paramref name="uniqueId"/> too, when given
    /// </summary>
    protected async Task ServeCachedMissByGlobalTransitIdAsync(OwnerSession owner, Guid driveId, Guid globalTransitId,
        Guid? uniqueId = null)
    {
        List<string> keys = [$"{driveId}:globaltransit:{globalTransitId}"];
        if (uniqueId is { } uid)
        {
            keys.Add($"{driveId}:unique:{uid}");
        }

        await using var scope = await ServeCachedRowAsync(owner, driveId, keys, row: null);
        var table = scope.Resolve<TableDriveMainIndexCached>();
        Assert.That(await table.GetByGlobalTransitIdAsync(driveId, globalTransitId), Is.Null,
            "precondition: the server reads the miss (has the cache key changed?)");
        if (uniqueId is { } planted)
        {
            Assert.That(await table.GetByUniqueIdAsync(driveId, planted), Is.Null,
                "precondition: the server reads the unique id's miss (has the cache key changed?)");
        }
    }

    /// <summary>
    /// Forgets the header rows cached, then fills each of <paramref name="keys"/> of <see cref="TableDriveMainIndexCached"/>
    /// (its prefix, the drive's tag) with <paramref name="row"/> through the cache's public get-or-set, so the server serves
    /// it as its own.  Returns the scope, for the caller's check that it does.
    /// </summary>
    private async Task<ILifetimeScope> ServeCachedRowAsync(OwnerSession owner, Guid driveId, List<string> keys,
        DriveMainIndexRecord? row)
    {
        await ForgetCachedHeaderRowsAsync(owner);
        var scope = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope();
        try
        {
            var cache = scope.Resolve<IIdentityTransactionalCacheFactory>().Create(TableDriveMainIndexCached.KeyPrefix, "DriveMainIndex");
            foreach (var key in keys)
            {
                await cache.GetOrSetAsync(key, _ => Task.FromResult(row), TimeSpan.FromHours(1), tags: [$"driveId:{driveId}"]);
            }

            return scope;
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    /// <summary>Drops every header row <paramref name="owner"/>'s server has cached, stale ones included</summary>
    protected async Task ForgetCachedHeaderRowsAsync(OwnerSession owner)
    {
        await using var scope = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope();
        await scope.Resolve<TableDriveMainIndexCached>().InvalidateAllAsync();
    }

    /// <summary>Where <paramref name="owner"/>'s payload store keeps each payload and thumbnail a file lists</summary>
    protected async Task<List<string>> StoredObjectPathsAsync(OwnerSession owner, TargetDrive drive, Guid fileId)
    {
        var header = (await owner.Drives.Reader.GetFileHeaderAsync(drive.Alias, fileId)).Content!;
        var paths = TenantPaths(owner);
        return header.FileMetadata.Payloads.SelectMany(p => p.Thumbnails
                .Select(t => paths.GetThumbnailDirectoryAndFileName(drive.Alias, fileId, p.Key, p.Uid, t.PixelWidth, t.PixelHeight))
                .Prepend(paths.GetPayloadDirectoryAndFileName(drive.Alias, fileId, p.Key, p.Uid)))
            .ToList();
    }

    /// <summary>
    /// No payload bytes on <paramref name="owner"/>'s drive, stored or staged: a refused payload leaves none behind, and
    /// nothing at all is left in the upload folder (#2223)
    /// </summary>
    protected async Task AssertNoPayloadFilesAsync(OwnerSession owner, TargetDrive drive)
    {
        await StagedDeletesDoneAsync(owner);
        var paths = TenantPaths(owner);
        var leftovers = FilesUnder(paths.GetDrivePayloadPath(drive.Alias), "*.payload")
            .Concat(FilesUnder(paths.GetDriveUploadPath(drive.Alias)));
        Assert.That(leftovers, Is.Empty, "nothing from a refused write may be left on the receiving server");
    }

    /// <summary>
    /// What <paramref name="owner"/>'s server still has staged for a drive, once the staged-file deletes queued so far
    /// are done: they run in the background (#2221), so a listing right after a request could still see them
    /// </summary>
    protected static async Task<string[]> StagedFilesAsync(OwnerSession owner, Guid driveAlias)
    {
        await StagedDeletesDoneAsync(owner);
        var paths = owner.Host.GetTenantScope(owner.Identity.DomainName).Resolve<TenantContext>().TenantPathManager;
        return FilesUnder(paths.GetDriveUploadPath(driveAlias));
    }

    /// <summary>
    /// Waits for the staged-file deletes queued so far on <paramref name="owner"/>'s host. The deleter works through its
    /// queue in order on one thread, so once a marker queued now is gone, every delete queued before it is done.
    /// </summary>
    protected static async Task StagedDeletesDoneAsync(OwnerSession owner)
    {
        var deleter = owner.Host.GetTenantScope(owner.Identity.DomainName).Resolve<StagedFileDeleter>();
        var marker = System.IO.Path.GetTempFileName();
        deleter.Enqueue([marker]);
        await Poll.UntilAsync(() => Task.FromResult(!System.IO.File.Exists(marker)), TimeSpan.FromSeconds(30),
            () => $"the staged-file deleter didn't reach the marker {marker}");
    }

    /// <summary>
    /// Files under <paramref name="directory"/> and its subdirectories; none when it does not exist
    /// </summary>
    protected static string[] FilesUnder(string directory, string pattern = "*") =>
        System.IO.Directory.Exists(directory)
            ? System.IO.Directory.GetFiles(directory, pattern, System.IO.SearchOption.AllDirectories)
            : [];

    /// <summary>The drive's row as stored, read past the cache.</summary>
    protected async Task<DrivesRecord> DriveRowAsync(OwnerSession owner, TargetDrive drive)
    {
        await using var scope = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope();
        var row = await scope.Resolve<TableDrivesCached>().GetDriveDirectAsync(drive.Alias);
        Assert.That(row, Is.Not.Null, $"no row for drive {drive}");
        return row!;
    }

    /// <summary>
    /// An owner <see cref="IOdinContext"/> and the tenant scope it came from — what a test needs to call
    /// a service (a version-upgrade pass, say) directly rather than over HTTP.
    /// </summary>
    /// <remarks>
    /// Here rather than in each fixture: a dozen-odd fixtures once grew their own byte-identical copy of
    /// this, so a change to how the context is built (a new <c>OdinClientContext</c> field, say) meant a
    /// dozen edits.
    /// </remarks>
    protected async Task<(ILifetimeScope Scope, IOdinContext Context)> MigrationContextAsync(OwnerSession owner)
    {
        var scope = Host.GetTenantScope(owner.Identity.DomainName);
        return (scope, await BuildOwnerContextAsync(scope, owner));
    }

    /// <summary>
    /// The protected built-in drives a new identity has before its owner's browser has run: all but the ones the
    /// browser creates zero knowledge (PlatformApps.BrowserMadeDrives), which the server leaves out at setup.
    /// </summary>
    protected static List<TargetDrive> ProtectedDrivesMadeAtSetup =>
        PlatformApps.ProtectedDrives
            .Where(d => PlatformApps.BrowserMadeDrives.All(b => b.TargetDrive != d)).ToList();

    /// <summary>The seeded circles setup makes: those whose app has no browser-made drive to wait for.</summary>
    protected static List<CircleDefinition> CirclesMadeAtSetup =>
        PlatformApps.Provisioned
            .Where(a => !a.Drives.Any(d => PlatformApps.BrowserMadeDrives.Contains(d)))
            .SelectMany(a => a.Circles).ToList();

    /// <summary>
    /// Gives a registered app these drive grants, replacing any it holds on those drives and keeping the rest: for a test
    /// on an older identity, whose Chat still holds the Contact, Profile and mini apps' drives a new identity's Chat isn't
    /// given.  The transient drive is left for the grant to add back, as it does for an app that uses transit.
    /// </summary>
    protected async Task SetAppDriveGrantsAsync(OwnerSession owner, Guid appId,
        params (TargetDrive Drive, DrivePermission Permission)[] grants)
    {
        var (scope, odinContext) = await MigrationContextAsync(owner);
        await SetAppDriveGrantsAsync(scope.Resolve<AppRegistrationService>(), odinContext, appId, grants);
    }

    /// <summary>As the overload above, in a scope and owner context the test already holds.</summary>
    protected static async Task SetAppDriveGrantsAsync(AppRegistrationService registrations, IOdinContext odinContext,
        Guid appId, params (TargetDrive Drive, DrivePermission Permission)[] grants)
    {
        var app = await registrations.GetAppRegistration(appId, odinContext);
        Assert.That(app, Is.Not.Null, $"arrange: app {appId} is not registered");
        var replaced = grants.Select(g => g.Drive).Append(SystemDriveConstants.TransientTempDrive).ToHashSet();
        await registrations.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = appId,
            PermissionSet = app!.Grant.PermissionSet,
            Drives = app.Grant.DriveGrants.Select(g => g.PermissionedDrive).Where(d => !replaced.Contains(d.Drive))
                .Concat(grants.Select(g => new PermissionedDrive { Drive = g.Drive, Permission = g.Permission }))
                .Select(d => new DriveGrantRequest { PermissionedDrive = d })
                .ToList()
        }, odinContext);
    }

    /// <summary>Puts the owner's data at the newest version that only a Nudge step waits for.</summary>
    protected Task ForceNudgeOnlyVersionAsync(OwnerSession owner) => ForceVersionWaitingForAsync(owner, DataUpgradeLevel.Nudge);

    /// <summary>
    /// Puts the owner's data at the newest version whose waiting steps ask <paramref name="level"/> at most, and returns
    /// it; inconclusive when the release has none.
    /// </summary>
    protected async Task<int> ForceVersionWaitingForAsync(OwnerSession owner, DataUpgradeLevel level)
    {
        var versions = Enumerable.Range(0, Odin.Services.Version.DataVersionNumber)
            .Where(v => DataUpgradeLevels.Waiting(v) == level).ToList();
        Assume.That(versions, Is.Not.Empty, $"a version of the release waits for a {level} step at most");
        await Host.GetTenantScope(owner.Identity.DomainName).Resolve<TenantConfigService>().ForceVersionNumberAsync(versions.Last());
        return versions.Last();
    }

    /// <summary>Gives a registered app these permission keys in place of those it holds, keeping its drive grants.</summary>
    protected static Task SetKeysAsync(AppRegistrationService registrations, RedactedAppRegistration app,
        IEnumerable<int> keys, IOdinContext odinContext) =>
        registrations.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
        {
            AppId = app.AppId,
            PermissionSet = new PermissionSet(keys),
            // Not the transient drive: the grant adds it back for an app that uses transit
            Drives = app.Grant.DriveGrants.Where(g => g.PermissionedDrive.Drive != SystemDriveConstants.TransientTempDrive)
                .Select(g => new DriveGrantRequest { PermissionedDrive = g.PermissionedDrive }).ToList()
        }, odinContext);

    /// <summary>
    /// The Chat, Vault and Email drives an identity made before they were created private (docs/zero-knowledge-drive-api-plan.md,
    /// 4.7, 4.8; Chat's, #2418) has: Collaborative, created by the server at setup, with their provisioned apps and circles.  What the
    /// upgrade tests start from; an identity made now has none of them until the owner's browser creates them.  Of the other
    /// browser-made drives (Filesync's, Photobase's, Location's), only that of the app <paramref name="installedApp"/>
    /// names, as an older identity with that app has it.
    /// </summary>
    protected async Task GiveTheDrivesAnOlderIdentityHasAsync(OwnerSession owner, Guid? installedApp = null)
    {
        var (scope, odinContext) = await MigrationContextAsync(owner);
        await OlderIdentityDrives.GiveAsync(scope, odinContext, d =>
            d.TargetDrive == ChatApp.ChatDrive || d.TargetDrive == VaultApp.VaultDrive || d.TargetDrive == EmailApp.EmailDrive ||
            d.AppId == installedApp);
    }

    /// <summary>
    /// The Chat drive an identity made before it was created Private (#2418) has, and keeps: Server Share, created by the
    /// server at setup, with the Chat circle and the Chat app's registration.  What a test that uses the Chat drive as a
    /// Server Share drive starts from; an identity made now has none of the three until the owner's browser creates the
    /// drive.
    /// </summary>
    protected async Task GiveTheChatDriveAnOlderIdentityHasAsync(OwnerSession owner)
    {
        var (scope, odinContext) = await MigrationContextAsync(owner);
        await OlderIdentityDrives.GiveChatAsync(scope, odinContext);
    }

    /// <summary>
    /// Runs the version upgrade from the identity's stored version, and fails unless it reached the release version.
    /// </summary>
    protected async Task RunUpgradeAsync(OwnerSession owner)
    {
        var (scope, _) = await MigrationContextAsync(owner);
        var (iv, encryptedToken) = AesCbc.Encrypt(owner.Token.ToPortableBytes(),
            scope.Resolve<TenantContext>().TemporalEncryptionKey);
        await scope.Resolve<VersionUpgradeService>().UpgradeAsync(new VersionUpgradeJobData
        {
            Tenant = owner.Identity,
            Iv = iv,
            EncryptedToken = encryptedToken
        }, CancellationToken.None);

        // UpgradeAsync records a failure rather than throwing it; the log names the phase.
        var config = scope.Resolve<TenantConfigService>();
        var failure = await config.GetVersionFailureInfoAsync();
        Assert.That(failure, Is.Null, $"the upgrade failed at v{failure?.FailedDataVersionNumber}; see the log");
        Assert.That((await config.GetVersionInfoAsync()).DataVersionNumber, Is.EqualTo(Odin.Services.Version.DataVersionNumber));
    }

    protected IJobManager Jobs => Host.Server.Services.GetRequiredService<IJobManager>();

    protected Guid IdentityId(string domain) =>
        Host.GetTenantScope(domain).Resolve<TenantContext>().DotYouRegistryId;

    /// <summary>
    /// Runs the owner's drive purge jobs until none is left -- the test host does not run jobs on its own -- or for
    /// <paramref name="maxRuns"/> rounds, and returns how many rounds it took. A finished purge job deletes itself.
    /// </summary>
    protected Task<int> RunPurgeAsync(OwnerSession owner, int maxRuns = 20) => RunJobsAsync(owner, DrivePurgeJob.JobTypeId, maxRuns);

    /// <summary>The ids of the owner's queued jobs of <paramref name="jobTypeId"/>.</summary>
    protected async Task<List<Guid>> JobsOfAsync(OwnerSession owner, Guid jobTypeId) =>
        (await Jobs.GetJobsByIdentityIdAsync(IdentityId(owner.Identity.DomainName)))
        .Where(j => j.jobType == jobTypeId.ToString())
        .Select(j => j.id)
        .ToList();

    /// <summary>
    /// Runs the owner's jobs of <paramref name="jobTypeId"/> as <see cref="RunPurgeAsync"/> runs the purge: until none
    /// is left (a job deleted once it succeeds) or for <paramref name="maxRuns"/> rounds; returns how many it took.
    /// </summary>
    protected async Task<int> RunJobsAsync(OwnerSession owner, Guid jobTypeId, int maxRuns = 20)
    {
        for (var runs = 0; runs < maxRuns; runs++)
        {
            var jobs = await JobsOfAsync(owner, jobTypeId);
            if (jobs.Count == 0)
            {
                return runs;
            }

            foreach (var job in jobs)
            {
                await Jobs.RunJobNowAsync(job, CancellationToken.None);
            }
        }

        return maxRuns;
    }

    /// <summary>
    /// An owner context carrying the master key, built from a logged-in owner session.
    /// </summary>
    protected static async Task<IOdinContext> BuildOwnerContextAsync(ILifetimeScope scope, OwnerSession owner)
    {
        var authService = scope.Resolve<OwnerAuthenticationService>();
        var odinContext = new OdinContext();

        await authService.UpdateOdinContextAsync(owner.Token, new OdinClientContext(), odinContext);
        odinContext.Caller!.AssertHasMasterKey();
        return odinContext;
    }
}
