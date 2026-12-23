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

    /// <summary>The individual circles they were in when the connection was deleted, and not yet found with a member.</summary>
    public List<Guid> CircleIds { get; set; } = [];

    /// <summary>The circles whose withdrawal has begun: finished, whoever is in them by then, so none is left half withdrawn.</summary>
    public List<Guid> Withdrawing { get; set; } = [];
}

/// <summary>
/// After a disconnect, withdraws the shares of the person's individual circles on every Private Share drive, then
/// deletes those circles (docs/file-access.md, "Sharing with one person").  A batch per run, so a person with many
/// shares doesn't hold a request, or the identity's database, for the length of it.
/// </summary>
/// <remarks>
/// Each run reads what is left from the rows, so a run that fails part-way is finished by the retry, and a share
/// already withdrawn isn't written again.  A circle with a member again before its withdrawal begins (the person
/// reconnected and was added back) is left with its shares; one found with a member after it began has all its shares
/// withdrawn and is kept.  A group circle never comes here: its other members keep its shares.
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
        job.Data = new WithdrawDisconnectedSharesJobData { Tenant = tenantContext.HostOdinId, Person = person, CircleIds = individual };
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
            var shares = scope.Resolve<DriveShareService>();
            var circles = scope.Resolve<CircleDefinitionService>();
            var mediator = scope.Resolve<IMediator>();
            var drives = (await scope.Resolve<IDriveManager>().GetDrivesAsync(PageOptions.All, FileTtlJobContext.BuildSystemContext(tenant)))
                .Results.Where(d => d.IsSelectiveShare).ToList();
            var odinContext = FileTtlJobContext.BuildSystemContext(tenant, drives.Select(d => d.TargetDriveInfo).ToArray());

            var withdrawn = 0;
            foreach (var circleId in Data.CircleIds.ToList())
            {
                var circle = await db.CircleCached.GetAsync(circleId);
                if (circle == null)
                {
                    continue;
                }

                if (!Data.Withdrawing.Contains(circleId))
                {
                    if (await HasMembersAsync(db, circleId))
                    {
                        logger.LogInformation("{job}: circle {circle} of {person} has a member again; its shares stay",
                            nameof(WithdrawDisconnectedSharesJob), circleId, Data.Person);
                        Data.CircleIds.Remove(circleId);
                        continue;
                    }

                    Data.Withdrawing.Add(circleId);
                }

                foreach (var drive in drives)
                {
                    withdrawn += await shares.WithdrawCircleSharesAsync(drive, circleId, BatchSize - withdrawn, odinContext);
                    if (withdrawn >= FailAfterForTests)
                    {
                        throw new InvalidOperationException($"{nameof(FailAfterForTests)} after {withdrawn} shares");
                    }

                    if (withdrawn == BatchSize)
                    {
                        return JobExecutionResult.Repeat(DateTimeOffset.UtcNow);
                    }
                }

                if (await HasMembersAsync(db, circleId))
                {
                    logger.LogInformation("{job}: circle {circle} of {person} has a member again; its shares are withdrawn, " +
                                          "the circle is kept", nameof(WithdrawDisconnectedSharesJob), circleId, Data.Person);
                    continue;
                }

                await circles.DeleteAsync(new GuidId(circleId), circle.AppId);
                await mediator.Publish(new CircleDefinitionChangedNotification
                {
                    OdinContext = odinContext,
                    CircleId = circleId,
                    Change = CircleDefinitionChangeType.Deleted,
                }, cancellationToken);
            }

            logger.LogInformation("{job}: the shares of {person}'s individual circles are withdrawn and the circles deleted",
                nameof(WithdrawDisconnectedSharesJob), Data.Person);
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

    private static async Task<bool> HasMembersAsync(IdentityDatabase db, Guid circleId) =>
        (await db.CircleMemberCached.GetCircleMembersAsync(circleId)).Count > 0;

    public override string SerializeJobData() => OdinSystemSerializer.Serialize(Data);

    public override void DeserializeJobData(string json) =>
        Data = OdinSystemSerializer.DeserializeOrThrow<WithdrawDisconnectedSharesJobData>(json);
}
