#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using MediatR;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Core.Logging.Hostname;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Time;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.Base;
using Odin.Services.Drives.FileSystem.Base.Ttl;
using Odin.Services.Drives.Management;
using Odin.Services.JobManagement;
using Odin.Services.JobManagement.Jobs;
using Odin.Services.Mediator;
using Odin.Services.Membership.Circles;
using Odin.Services.Tenant.Container;

namespace Odin.Services.Drives.Shares;

public class WithdrawDisconnectedSharesJobData
{
    public OdinId? Tenant { get; set; }

    /// <summary>Who was disconnected, for the log.</summary>
    public OdinId? Person { get; set; }

    /// <summary>When: with the person back in the circle, a share written later is not the job's to withdraw.</summary>
    public UnixTimeUtc Disconnected { get; set; }

    /// <summary>The individual circles they were in when the connection was deleted, once decided only those to withdraw.</summary>
    public List<Guid> CircleIds { get; set; } = [];

    /// <summary>
    /// Whether the circles with a member again are out of <see cref="CircleIds"/>.  Asked once, and saved before the first
    /// withdrawal, so no circle is left half withdrawn when its member comes back between runs.
    /// </summary>
    public bool Decided { get; set; }
}

/// <summary>
/// After a disconnect, withdraws the shares of the person's individual circles on every Private Share drive, then
/// deletes those circles (docs/file-access.md, "Sharing with one person").  A batch per run, so a person with many
/// shares doesn't hold a request, or the identity's database, for the length of it.
/// </summary>
/// <remarks>
/// Each run reads what is left from the rows, so a run that fails part-way is finished by the retry, and a share
/// already withdrawn isn't written again.  The first run only decides: a circle with a member again (the person
/// reconnected and was added back) is left with its shares.  From then on a circle has all its shares from before the
/// disconnect withdrawn, and is kept if it has a member by the end.  A group circle never comes here: its other members
/// keep its shares.
/// </remarks>
// ReSharper disable once ClassNeverInstantiated.Global (instantiated by DI via the job type registry)
public class WithdrawDisconnectedSharesJob(IMultiTenantContainer tenantContainer, ILogger<WithdrawDisconnectedSharesJob> logger)
    : AbstractJob
{
    public static readonly Guid JobTypeId = Guid.Parse("e3a51f0c-7b2d-4c86-9f14-2d8b6a0c5e93");
    public override string JobType => JobTypeId.ToString();

    /// <summary>Shares withdrawn per run. Internal so a test can force several runs without hundreds of files.</summary>
    internal static int BatchSize = 500;

    /// <summary>Test seam: a run throws once it has withdrawn this many shares, to test the retry after a partial failure.</summary>
    internal static int? FailAfterForTests;

    public const int MaxAttempts = 20;
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

    // Safe to run again from its saved data: a run reads what is left from the rows. A run is one batch, far below this
    public override TimeSpan? RescheduleIfOrphanedAfter => TimeSpan.FromMinutes(30);

    public WithdrawDisconnectedSharesJobData Data { get; set; } = new();

    /// <summary>
    /// Queues the job for <paramref name="person"/>'s individual circles among <paramref name="circleIds"/>; none, no job.
    /// Read the circles before the connection is deleted: the delete takes the person out of them.
    /// </summary>
    public static async Task ScheduleAsync(IJobManager jobManager, IdentityDatabase db, TenantContext tenantContext, OdinId person,
        IEnumerable<Guid> circleIds)
    {
        var individual = new List<Guid>();
        foreach (var circleId in circleIds)
        {
            if ((await db.CircleCached.GetAsync(circleId))?.Designation == (int)CircleDesignation.Individual)
            {
                individual.Add(circleId);
            }
        }

        if (individual.Count == 0)
        {
            return;
        }

        var job = jobManager.NewJob<WithdrawDisconnectedSharesJob>(tenantContext.DotYouRegistryId);
        job.Data = new WithdrawDisconnectedSharesJobData
        {
            Tenant = tenantContext.HostOdinId, Person = person, Disconnected = UnixTimeUtc.Now(), CircleIds = individual
        };
        await jobManager.ScheduleJobAsync(job, new JobSchedule
        {
            RunAt = DateTimeOffset.UtcNow,
            MaxAttempts = MaxAttempts,
            RetryDelay = RetryDelay,
            OnSuccessDeleteAfter = TimeSpan.Zero,
            OnFailureDeleteAfter = TimeSpan.FromDays(7),
        });
    }

    public override async Task<JobExecutionResult> Run(CancellationToken cancellationToken)
    {
        if (Data.Tenant == null || !OdinId.IsValid(Data.Tenant.Value.DomainName))
        {
            logger.LogError("{job} received an empty/invalid tenant; aborting", nameof(WithdrawDisconnectedSharesJob));
            return JobExecutionResult.Abort();
        }

        var tenant = Data.Tenant.Value;
        var tenantScope = tenantContainer.LookupTenantScope(tenant);
        if (tenantScope == null)
        {
            logger.LogError("{job} could not resolve tenant scope for {tenant}; aborting", nameof(WithdrawDisconnectedSharesJob), tenant);
            return JobExecutionResult.Abort();
        }

        try
        {
            await using var scope = tenantScope.BeginLifetimeScope($"{nameof(WithdrawDisconnectedSharesJob)}:Run:{tenant}:{Guid.NewGuid()}");
            scope.Resolve<IStickyHostname>().Hostname = $"{tenant}&";

            var db = scope.Resolve<IdentityDatabase>();
            if (!Data.Decided)
            {
                return await DecideAsync(db);
            }

            var shares = scope.Resolve<DriveShareService>();
            var circles = scope.Resolve<CircleDefinitionService>();
            var mediator = scope.Resolve<IMediator>();
            var drives = await PrivateShareDrivesAsync(db, scope.Resolve<IDriveManager>());
            var odinContext = FileTtlJobContext.BuildSystemContext(tenant, drives.Select(d => d.TargetDriveInfo).ToArray());

            var withdrawn = 0;
            foreach (var circleId in Data.CircleIds)
            {
                // With no member the circle is about to go, and no share may outlive it, whenever it was written: one that
                // raced the disconnect, or one from a reconnect ended since
                var writtenBy = await HasMembersAsync(db, circleId) ? Data.Disconnected : new UnixTimeUtc(long.MaxValue);
                foreach (var drive in drives)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    withdrawn += await shares.WithdrawCircleSharesAsync(drive, circleId, writtenBy, BatchSize - withdrawn,
                        odinContext);
                    if (withdrawn >= FailAfterForTests)
                    {
                        throw new InvalidOperationException($"{nameof(FailAfterForTests)} after {withdrawn} shares");
                    }

                    if (withdrawn == BatchSize)
                    {
                        return JobExecutionResult.Repeat(DateTimeOffset.UtcNow);
                    }
                }

                // Gone already when the owner's client, or another disconnect's job, deleted it; kept when its member is back
                var circle = await db.CircleCached.GetAsync(circleId);
                if (circle == null || await HasMembersAsync(db, circleId))
                {
                    continue;
                }

                await circles.DeleteAsync(new GuidId(circleId), circle.AppId);
                await mediator.Publish(new CircleDefinitionChangedNotification
                {
                    OdinContext = odinContext,
                    CircleId = circleId,
                    Change = CircleDefinitionChangeType.Deleted,
                }, CancellationToken.None); // the circle is gone: a retry wouldn't tell of it
            }

            logger.LogInformation("{job}: done with the individual circles of {person}", nameof(WithdrawDisconnectedSharesJob), Data.Person);
            return JobExecutionResult.Success();
        }
        catch (OperationCanceledException)
        {
            // The host is stopping: the job manager puts the job back without counting the run
            throw;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Withdrawing the shares of {person}'s individual circles failed", Data.Person);
            return JobExecutionResult.Fail();
        }
    }

    private async Task<JobExecutionResult> DecideAsync(IdentityDatabase db)
    {
        var withdraw = new List<Guid>();
        foreach (var circleId in Data.CircleIds)
        {
            if (await HasMembersAsync(db, circleId))
            {
                logger.LogInformation("{job}: circle {circle} of {person} has a member again; its shares stay",
                    nameof(WithdrawDisconnectedSharesJob), circleId, Data.Person);
            }
            else
            {
                withdraw.Add(circleId);
            }
        }

        Data.CircleIds = withdraw;
        Data.Decided = true;

        // A repeat saves the decision, before anything is withdrawn by it
        return withdraw.Count == 0 ? JobExecutionResult.Success() : JobExecutionResult.Repeat(DateTimeOffset.UtcNow);
    }

    // From the table, not GetDrivesAsync, which leaves archived drives out for all but the owner console: a share left on
    // one would be live again once it is unarchived
    private static async Task<List<StorageDrive>> PrivateShareDrivesAsync(IdentityDatabase db, IDriveManager driveManager)
    {
        var drives = new List<StorageDrive>();
        foreach (var record in (await db.DrivesCached.GetList(int.MaxValue, null)).Records)
        {
            if (await driveManager.GetDriveAsync(record.DriveId) is { IsSelectiveShare: true } drive)
            {
                drives.Add(drive);
            }
        }

        return drives;
    }

    private static async Task<bool> HasMembersAsync(IdentityDatabase db, Guid circleId) =>
        (await db.CircleMemberCached.GetCircleMembersAsync(circleId)).Count > 0;

    public override string SerializeJobData() => OdinSystemSerializer.Serialize(Data);

    public override void DeserializeJobData(string json) =>
        Data = OdinSystemSerializer.DeserializeOrThrow<WithdrawDisconnectedSharesJobData>(json);
}
