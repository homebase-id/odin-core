using Odin.Services.Drives.Management;
using Odin.Services.Drives.Shares;
using System;
using Autofac;
using Odin.Services.Admin.Tenants.Jobs;
using Odin.Services.AppNotifications.Push.Scheduled;
using Odin.Services.Authentication.Owner;
using Odin.Services.Configuration.VersionUpgrade;
using Odin.Services.DataSubscription.Follower;
using Odin.Services.JobManagement.Jobs;
using Odin.Services.Registry.Registration;
using Odin.Services.Security.Email;
using Odin.Services.Security.Job;
using Odin.Services.Drives.FileSystem.Base.Ttl;
using Odin.Services.Email.Relay;

using Odin.Services.Registry.PayloadMove;

namespace Odin.Services.JobManagement;

public static class JobExtensions
{
    public static ContainerBuilder AddJobManagerServices(this ContainerBuilder cb)
    {
        cb.RegisterType<JobManager>()
            .As<IJobManager>()
            .InstancePerDependency();

        var jobTypeRegistry = new JobTypeRegistry();
        cb.RegisterInstance(jobTypeRegistry)
            .As<IJobTypeRegistry>()
            .SingleInstance();

        //
        // Register active jobs here.
        //

        jobTypeRegistry.RegisterJobType<ExportTenantJob>(cb, ExportTenantJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<DeleteTenantJob>(cb, DeleteTenantJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<SendProvisioningCompleteEmailJob>(cb, SendProvisioningCompleteEmailJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<VersionUpgradeJob>(cb, VersionUpgradeJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<SendRecoveryModeVerificationEmailJob>(cb, SendRecoveryModeVerificationEmailJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<SendEmailJob>(cb, SendEmailJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<SecurityHealthCheckJob>(cb, SecurityHealthCheckJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<ScheduledNotificationJob>(cb, ScheduledNotificationJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<MailRelayOnboardingJob>(cb, MailRelayOnboardingJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<ExpireFileJob>(cb, ExpireFileJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<ReapFileJob>(cb, ReapFileJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<DrivePurgeJob>(cb, DrivePurgeJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<SyncChannelFilesJob>(cb, SyncChannelFilesJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<PayloadMoveJob>(cb, PayloadMoveJob.JobTypeId);
        jobTypeRegistry.RegisterJobType<WithdrawDisconnectedSharesJob>(cb, WithdrawDisconnectedSharesJob.JobTypeId);


        //
        // Deprecated job types here.
        // Type must be DeprecatedJob
        // Id must be the JobType ID of the job type that no longer exists.
        //

        // Old IcrKeyAvailableJob
        jobTypeRegistry.RegisterJobType<DeprecatedJob>(cb, Guid.Parse("59d25227-25c1-4b26-b1e6-c50612eb15e3"));

        return cb;
    }
}