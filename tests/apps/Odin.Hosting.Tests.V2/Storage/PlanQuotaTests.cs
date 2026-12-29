#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Autofac;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Core.Storage.Cache;
using Odin.Core.Storage.Database.System;
using Odin.Core.Storage.Database.System.Table;
using Odin.Core.Time;
using Odin.Core.Serialization;
using Odin.Hosting.Tests;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Hosting;
using Odin.Services.Admin.Tenants;
using Odin.Services.Configuration;
using Odin.Services.Base;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Email;
using Odin.Services.Registry;
using Odin.Services.Tenant.Container;
using Refit;
using Odin.Hosting.Tests.V2.PublicPage;

namespace Odin.Hosting.Tests.V2.Storage;

public interface IPlanClient
{
    [Get("/api/v2/plan")]
    Task<ApiResponse<IdentityPlan>> GetPlan();
}

/// <summary>
/// Quotas (docs/hosting-plans.md) with the host's default quota at 1 byte, so an identity without one of its own
/// is over it as soon as it stores anything: headers still upload, payloads are refused with 507, and the plan
/// endpoint says so to the owner and apps, with the hosting provider to ask for more.
/// </summary>
[TestFixture]
public class PlanQuotaTests : V2Fixture
{
    protected override IReadOnlyDictionary<string, string?> ConfigOverrides => new Dictionary<string, string?>
    {
        ["HostingProvider:DefaultQuotaBytes"] = "1",
        ["HostingProvider:DisplayName"] = "Test Hosting",
        ["HostingProvider:UpgradeUrl"] = "https://billing.example.com/upgrade",
    };

    [Test]
    public async Task OverQuotaAHeaderStillUploads()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await CreateDriveAsync(owner);
        await StoreSomethingAsync(owner, drive);

        // Over the quota now, and a second header still goes in
        await StoreSomethingAsync(owner, drive);
    }

    [Test]
    public async Task OverQuotaAPayloadIsRefused()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await CreateDriveAsync(owner);
        await StoreSomethingAsync(owner, drive);

        var response = await UploadPayloadAsync(owner, drive);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InsufficientStorage), response.Error?.Content);
    }

    [Test]
    public async Task TheOwnerAndAnAppSeeThePlanItsUsageAndTheHostingProvider()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await StoreSomethingAsync(owner, await CreateDriveAsync(owner));
        var app = await AppSession.SetupAsync(owner, new PermissionSetGrantRequest
        {
            Drives = [],
            PermissionSet = new PermissionSet(new List<int>())
        });

        var ownerPlan = (await owner.RefitFor<IPlanClient>().GetPlan()).Content!;
        var appResponse = await app.RefitFor<IPlanClient>().GetPlan();

        Assert.That(appResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        // The test identities' own plan label (DevEnvironmentSetup), with no quota of their own: the default
        Assert.That(ownerPlan.Id, Is.EqualTo("dev-domain"));
        Assert.That(ownerPlan.PublicWebPresence, Is.True);
        Assert.That(ownerPlan.Storage.QuotaBytes, Is.EqualTo(1));
        Assert.That(ownerPlan.Storage.UsedBytes, Is.GreaterThan(0));
        Assert.That(ownerPlan.Storage.IsOverQuota, Is.True);
        Assert.That(ownerPlan.HostingProvider!.DisplayName, Is.EqualTo("Test Hosting"));
        Assert.That(ownerPlan.HostingProvider.UpgradeUrl,
            Does.StartWith($"https://billing.example.com/upgrade?id={Identities.Frodo}&host="));
        Assert.That(appResponse.Content, Is.EqualTo(ownerPlan));
    }

    internal static Task<ApiResponse<UploadResult>> UploadPayloadAsync(OwnerSession owner, TargetDrive drive)
    {
        var payloads = new List<TestPayloadDefinition> { SamplePayloadDefinitions.GetPayloadDefinition1() };
        var manifest = new UploadManifest { PayloadDescriptors = payloads.ToPayloadDescriptorList().ToList() };
        return owner.V1.Drive.UploadNewFile(drive, SampleMetadataData.CreateWithContent(200, "x"), manifest, payloads);
    }

    // A header is enough to put the identity over a 1-byte quota
    internal static async Task StoreSomethingAsync(OwnerSession owner, TargetDrive drive)
    {
        var response = await owner.V1.Drive.UploadNewMetadata(drive, SampleMetadataData.Create(fileType: 100));
        Assert.That(response.IsSuccessStatusCode, Is.True, $"header upload: {response.StatusCode}");
    }

    internal static async Task<TargetDrive> CreateDriveAsync(OwnerSession owner)
    {
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "quota", allowAnonymousReads: false);
        return drive;
    }
}

/// <summary>
/// With no hosting provider configured: every identity has the default quota, 60 GB, and nobody to ask for more.
/// </summary>
[TestFixture]
public class PlanWithoutAHostingProviderTests : V2Fixture
{
    [Test]
    public async Task TheDefaultQuotaAndNoHostingProvider()
    {
        var owner = await LoginAsOwner(Identities.Frodo);

        var plan = (await owner.RefitFor<IPlanClient>().GetPlan()).Content!;

        Assert.That(plan.Storage.QuotaBytes, Is.EqualTo(OdinConfiguration.HostingProviderSection.SixtyGigabytes));
        Assert.That(plan.Storage.IsOverQuota, Is.False);
        Assert.That(plan.HostingProvider, Is.Null);
    }

    // The usage is the last sum plus what writes added since (TenantQuotaGuard, #2253): it counts an upload at once,
    // without summing again
    [Test]
    public async Task TheUsageCountsAnUploadAtOnce()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await PlanQuotaTests.CreateDriveAsync(owner);
        var before = (await owner.RefitFor<IPlanClient>().GetPlan()).Content!.Storage.UsedBytes;

        var upload = await PlanQuotaTests.UploadPayloadAsync(owner, drive);
        Assert.That(upload.IsSuccessStatusCode, Is.True, upload.Error?.Content);
        var header = (await owner.Drives.Reader.GetFileHeaderAsync(drive.Alias, upload.Content!.File.FileId)).Content!;

        var after = (await owner.RefitFor<IPlanClient>().GetPlan()).Content!.Storage.UsedBytes;
        Assert.That(after - before, Is.GreaterThanOrEqualTo(header.FileByteCount), $"usage {before} -> {after}");
    }

    [Test]
    public async Task ThePlanKeepsASumUntilItIsTenMinutesOld()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await PlanQuotaTests.StoreSomethingAsync(owner, await PlanQuotaTests.CreateDriveAsync(owner));
        var real = await UsedBytesAsync(owner);

        await KeepSumAsync(owner, 1, await CountAsync(owner), TimeSpan.FromMinutes(9));
        Assert.That(await UsedBytesAsync(owner), Is.LessThan(real), "a sum nine minutes old is kept");

        await KeepSumAsync(owner, 1, await CountAsync(owner), TimeSpan.FromMinutes(11));
        Assert.That(await UsedBytesAsync(owner), Is.GreaterThanOrEqualTo(real), "eleven minutes old: summed again, under the quota too");
    }

    [Test]
    public async Task OverByTheCountOnlyIsSummedAtOnce_OverByTheSumItselfIsSummedAgainAfterTenMinutes()
    {
        const long quota = OdinConfiguration.HostingProviderSection.SixtyGigabytes;
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await PlanQuotaTests.CreateDriveAsync(owner);
        await PlanQuotaTests.StoreSomethingAsync(owner, drive);
        var real = await UsedBytesAsync(owner);

        var count = await CountAsync(owner);
        await AddToCountAsync(owner, quota);
        await KeepSumAsync(owner, real, count, TimeSpan.Zero);
        var upload = await PlanQuotaTests.UploadPayloadAsync(owner, drive);
        Assert.That(upload.IsSuccessStatusCode, Is.True, $"over only by the count, a fresh sum: summed at once, and under: {upload.Error?.Content}");

        await KeepSumAsync(owner, quota, await CountAsync(owner), TimeSpan.FromMinutes(9));
        var refused = await PlanQuotaTests.UploadPayloadAsync(owner, drive);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.InsufficientStorage), "over by the sum itself, nine minutes old: kept");

        await KeepSumAsync(owner, quota, await CountAsync(owner), TimeSpan.FromMinutes(11));
        upload = await PlanQuotaTests.UploadPayloadAsync(owner, drive);
        Assert.That(upload.IsSuccessStatusCode, Is.True, $"over by the sum itself, eleven minutes old: summed again, and under: {upload.Error?.Content}");
    }

    [Test]
    public async Task ASumWithoutItsCountIsTheUsage_ACountThatWentBackIsSummedAgain()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await PlanQuotaTests.StoreSomethingAsync(owner, await PlanQuotaTests.CreateDriveAsync(owner));
        var real = await UsedBytesAsync(owner);

        await KeepSumAsync(owner, 1, null, TimeSpan.Zero);
        Assert.That(await UsedBytesAsync(owner), Is.EqualTo(1), "kept without its count (Redis didn't answer): the sum alone, nothing added");

        await KeepSumAsync(owner, 1, await CountAsync(owner) + 1_000_000, TimeSpan.Zero);
        Assert.That(await UsedBytesAsync(owner), Is.GreaterThanOrEqualTo(real), "the count went back (Redis lost it): summed again");
    }

    private static async Task<long> UsedBytesAsync(OwnerSession owner) =>
        (await owner.RefitFor<IPlanClient>().GetPlan()).Content!.Storage.UsedBytes;

    // TenantQuotaGuard's kept sum, as if taken `age` ago
    private async Task KeepSumAsync(OwnerSession owner, long sumBytes, long? addedBeforeSum, TimeSpan age)
    {
        var summedAt = new UnixTimeUtc(UnixTimeUtc.Now().milliseconds - (long)age.TotalMilliseconds);
        await Host.GetTenantScope(owner.Identity.DomainName).Resolve<ITenantLevel2Cache<TenantQuotaGuard>>()
            .SetAsync(TenantQuotaGuard.UsageKey, new TenantQuotaGuard.UsageSum(sumBytes, addedBeforeSum, summedAt), TimeSpan.FromDays(1));
    }

    private async Task<long> CountAsync(OwnerSession owner)
    {
        var tenant = Host.GetTenantScope(owner.Identity.DomainName);
        return (await tenant.Resolve<IAddedBytesCounter>().GetAsync(tenant.Resolve<OdinIdentity>().IdentityId))!.Value;
    }

    private async Task AddToCountAsync(OwnerSession owner, long bytes)
    {
        var tenant = Host.GetTenantScope(owner.Identity.DomainName);
        await tenant.Resolve<IAddedBytesCounter>().AddAsync(tenant.Resolve<OdinIdentity>().IdentityId, bytes);
    }
}

/// <summary>
/// An admin sets an identity's plan with what it gives: a bigger quota lets a payload in, a public web presence of
/// false takes the public page down, and values left out stay as they were.
/// </summary>
[TestFixture]
public class SetTenantPlanTests : V2Fixture
{
    private const string DevPlan = "dev-domain";

    protected override IReadOnlyDictionary<string, string?> ConfigOverrides => new Dictionary<string, string?>(TestAdminApi.Config())
    {
        // So the test identities, with no quota of their own, start over it
        ["HostingProvider:DefaultQuotaBytes"] = "1",
    };

    /// <summary>
    /// The plan lives in the identity registry, which the per-test reset does not restore
    /// </summary>
    [TearDown]
    public async Task RestorePlan()
    {
        await SetPlanAsync(Identities.Frodo.ToString(), DevPlan, 1, true, emailEnabled: false, emailAliasLimit: 0);
    }

    [Test]
    public async Task ABiggerQuotaLetsAPayloadIn()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var drive = await PlanQuotaTests.CreateDriveAsync(owner);
        await PlanQuotaTests.StoreSomethingAsync(owner, drive);
        Assert.That((await PlanQuotaTests.UploadPayloadAsync(owner, drive)).StatusCode,
            Is.EqualTo(HttpStatusCode.InsufficientStorage));

        var response = await SetPlanAsync(Identities.Frodo.ToString(), " veterans ", 1_099_511_627_776);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var change = OdinSystemSerializer.Deserialize<SetTenantPlanResponse>(await response.Content.ReadAsStringAsync());
        Assert.That(change!.PreviousPlanId, Is.EqualTo(DevPlan));

        var upload = await PlanQuotaTests.UploadPayloadAsync(owner, drive);
        Assert.That(upload.IsSuccessStatusCode, Is.True, upload.Error?.Content);

        var plan = (await owner.RefitFor<IPlanClient>().GetPlan()).Content!;
        Assert.That(plan.Id, Is.EqualTo("veterans"), "trimmed");
        Assert.That(plan.Storage.QuotaBytes, Is.EqualTo(1_099_511_627_776));
        Assert.That(plan.Storage.IsOverQuota, Is.False);
    }

    [Test]
    public async Task APlanWithoutAPublicWebPresenceTakesThePageDown()
    {
        // the owner's own switch is on; this test is about the plan's
        await PublicSiteTheme.SetAsync(await LoginAsOwner(Identities.Frodo), PublicSiteTheme.VerticalPosts);

        using var anonymous = Host.CreateAnonymousClient(Identities.Frodo);
        async Task<string> Home() => await (await anonymous.GetAsync("/ssr/home")).Content.ReadAsStringAsync();
        const string placeholder = "This is a Homebase ID.";

        Assert.That(await Home(), Does.Not.Contain(placeholder));

        Assert.That((await SetPlanAsync(Identities.Frodo.ToString(), "private", publicWebPresence: false)).StatusCode,
            Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await Home(), Does.Contain(placeholder));
        var owner = await LoginAsOwner(Identities.Frodo);
        Assert.That((await owner.RefitFor<IPlanClient>().GetPlan()).Content!.PublicWebPresence, Is.False);

        Assert.That((await SetPlanAsync(Identities.Frodo.ToString(), DevPlan, publicWebPresence: true)).StatusCode,
            Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await Home(), Does.Not.Contain(placeholder));
    }

    [Test]
    public async Task ValuesLeftOutStayAsTheyWere()
    {
        Assert.That((await SetPlanAsync(Identities.Frodo.ToString(), "first", 5000, false)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await SetPlanAsync(Identities.Frodo.ToString(), "second")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var owner = await LoginAsOwner(Identities.Frodo);
        var plan = (await owner.RefitFor<IPlanClient>().GetPlan()).Content!;
        Assert.That(plan.Id, Is.EqualTo("second"));
        Assert.That(plan.Storage.QuotaBytes, Is.EqualTo(5000));
        Assert.That(plan.PublicWebPresence, Is.False);
    }

    [Test]
    public async Task TheEmailAllowanceShowsInTheMailStatusAtOnce_AndLeftOutItStays()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var before = await MailStatusAsync(owner);
        Assert.That((before.EmailAllowed, before.MaxAliases), Is.EqualTo((false, 0)), "the host's default");

        await SetPlanOkAsync("email", emailEnabled: true, emailAliasLimit: 12);
        var status = await MailStatusAsync(owner);
        Assert.That((status.EmailAllowed, status.MaxAliases), Is.EqualTo((true, 12)));
        Assert.That(status.TenantMailEnabled, Is.False, "still whether the host runs email");

        await SetPlanOkAsync("other");
        status = await MailStatusAsync(owner);
        Assert.That((status.EmailAllowed, status.MaxAliases), Is.EqualTo((true, 12)), "left out: unchanged");

        await SetPlanOkAsync("other", emailEnabled: false);
        status = await MailStatusAsync(owner);
        Assert.That((status.EmailAllowed, status.MaxAliases), Is.EqualTo((false, 12)), "each on its own");
    }

    [Test]
    public async Task ANegativeAliasLimitIsRefused_AndZeroIsNot()
    {
        var refused = await SetPlanAsync(Identities.Frodo.ToString(), "nothing", emailAliasLimit: -1);
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        await SetPlanOkAsync("none", emailAliasLimit: 0);
    }

    [Test]
    public async Task TheEmailAllowanceSurvivesOtherChangesToTheRegistration()
    {
        await SetPlanOkAsync("email", emailEnabled: true, emailAliasLimit: 12);

        // Each rewrites the whole row
        await Registry.SetPublicWebPresenceAsync(Identities.Frodo, false);
        await Registry.SetStatusAsync(Identities.Frodo, TenantStatus.Paused);
        await Registry.ResumeAsync(Identities.Frodo);
        await Registry.MarkForDeletionAsync(Identities.Frodo);
        await Registry.UnmarkForDeletionAsync(Identities.Frodo);

        // From the row, as another node or a restart reads it
        var stored = new IdentityRegistration();
        await using var scope = BeginScope();
        var record = (await scope.Resolve<SystemDatabase>().Registrations.GetAsync(Registry.ResolveId(Identities.Frodo)!.Value))!;
        RegistrationJsonMapper.Apply(stored, record.disabled, record.json);
        Assert.That((stored.EmailEnabled, stored.EmailAliasLimit), Is.EqualTo(((bool?)true, (int?)12)));
    }

    [Test]
    public async Task TheEmailAllowanceSetOnAnotherNodeShowsHere()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await ChangeRowAsync(record =>
        {
            var registration = new IdentityRegistration();
            RegistrationJsonMapper.Apply(registration, record.disabled, record.json);
            registration.EmailEnabled = true;
            registration.EmailAliasLimit = 7;
            record.json = RegistrationJsonMapper.ToJson(registration);
        });
        await Registry.CatchUpAsync();

        var status = await MailStatusAsync(owner);
        Assert.That((status.EmailAllowed, status.MaxAliases), Is.EqualTo((true, 7)));
    }

    [TestCase(0L)]
    [TestCase(-5L)]
    public async Task AQuotaOfNothingIsRefused(long quotaBytes)
    {
        var response = await SetPlanAsync(Identities.Frodo.ToString(), "nothing", quotaBytes);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task AnEmptyPlanIsRefused()
    {
        var response = await SetPlanAsync(Identities.Frodo.ToString(), "  ");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task AnUnknownTenantIsNotFound()
    {
        var response = await SetPlanAsync("no-such-tenant.dotyou.cloud", "veterans");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    private Task<HttpResponseMessage> SetPlanAsync(string domain, string planId, long? quotaBytes = null,
        bool? publicWebPresence = null, bool? emailEnabled = null, int? emailAliasLimit = null) =>
        TestAdminApi.SetPlanAsync(Host, domain, planId, quotaBytes, publicWebPresence, emailEnabled, emailAliasLimit);

    private async Task SetPlanOkAsync(string planId, bool? emailEnabled = null, int? emailAliasLimit = null)
    {
        var response = await SetPlanAsync(Identities.Frodo.ToString(), planId, emailEnabled: emailEnabled, emailAliasLimit: emailAliasLimit);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
    }

    private static async Task<MailAppStatusResult> MailStatusAsync(OwnerSession owner) =>
        (await new V2MailClient(owner.Identity, owner.Factory).GetStatusAsync()).Content!;

    private IIdentityRegistry Registry => Host.Server.Services.GetRequiredService<IIdentityRegistry>();

    private ILifetimeScope BeginScope() =>
        Host.Server.Services.GetRequiredService<IMultiTenantContainer>().BeginLifetimeScope("SetTenantPlanTests");

    // Saves the row and raises the registry version as another node does, without this node's registry knowing
    private async Task ChangeRowAsync(Action<RegistrationsRecord> change)
    {
        var id = Registry.ResolveId(Identities.Frodo)!.Value;
        await using var scope = BeginScope();
        var systemDatabase = scope.Resolve<SystemDatabase>();
        await using var tx = await systemDatabase.BeginStackedTransactionAsync();
        var record = (await systemDatabase.Registrations.GetAsync(id))!;
        change(record);
        await systemDatabase.Registrations.UpdateAsync(record);
        await systemDatabase.Settings.BumpMonotonicAsync("registry-version");
        tx.Commit();
    }
}
