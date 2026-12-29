#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core.Serialization;
using Odin.Hosting.Controllers.PlanService;
using Odin.Services.Configuration;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Hosting;

namespace Odin.Hosting.Tests.V2.Storage;

/// <summary>
/// The plan service API (docs/hosting-plans.md section 9): raven-hosting reads and sets an identity's plan, on
/// the provisioning domain, with the plan service key and nothing else.
/// </summary>
[TestFixture]
public class PlanServiceApiTests : V2Fixture
{
    private const string Key = "plan-service-test-key";
    private const string ProvisioningDomain = "provisioning.dotyou.cloud";

    // The test identities' own plan label (DevEnvironmentSetup), and what they get back after each test
    private const string DevPlan = "dev-domain";
    private const long DefaultQuota = OdinConfiguration.HostingProviderSection.SixtyGigabytes;
    private const int DefaultAliasLimit = 3;

    protected override IReadOnlyDictionary<string, string?> ConfigOverrides => new Dictionary<string, string?>
    {
        ["Registry:AccountService:ApiKey"] = Key,
        // Not what a host defaults to unless configured, so a stored "no email" shows
        ["HostingProvider:DefaultEmailEnabled"] = "true",
        ["HostingProvider:DefaultEmailAliasLimit"] = DefaultAliasLimit.ToString(),
    };

    /// <summary>
    /// The plan lives in the identity registry, which the per-test reset does not restore
    /// </summary>
    [TearDown]
    public async Task RestorePlan()
    {
        await SetPlanAsync(Identities.Frodo.ToString(), DevPlan, DefaultQuota, true, emailEnabled: true, emailAliasLimit: DefaultAliasLimit);
    }

    [Test]
    public async Task TheServiceReadsAnIdentitysPlan()
    {
        var response = await SendAsync(HttpMethod.Get, $"identities/{Identities.Frodo}");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var identity = await ReadAsync(response);
        Assert.That(identity.Domain, Is.EqualTo(Identities.Frodo.ToString()));
        Assert.That(identity.PlanId, Is.EqualTo(DevPlan));
        Assert.That(identity.QuotaBytes, Is.EqualTo(DefaultQuota), "none of its own: the default");
        Assert.That(identity.PublicWebPresence, Is.True);
        Assert.That(identity.EmailEnabled, Is.True, "none of its own: the default");
        Assert.That(identity.EmailAliasLimit, Is.EqualTo(DefaultAliasLimit), "none of its own: the default");
        Assert.That(identity.UsedBytes, Is.GreaterThanOrEqualTo(0), "what the owner's own plan page says");
        Assert.That(identity.IsOverQuota, Is.False);
    }

    [Test]
    public async Task TheServiceSetsAPlanWithWhatItGives_AndSettingItAgainChangesNothing()
    {
        var first = await SetPlanAsync(Identities.Frodo.ToString(), "veterans", 1_099_511_627_776, false, "payment-1");
        var again = await SetPlanAsync(Identities.Frodo.ToString(), "veterans", 1_099_511_627_776, false, "payment-1");

        Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK), "a retry is fine");
        var read = await ReadAsync(await SendAsync(HttpMethod.Get, $"identities/{Identities.Frodo}"));
        Assert.That(read.PlanId, Is.EqualTo("veterans"));
        Assert.That(read.QuotaBytes, Is.EqualTo(1_099_511_627_776));
        Assert.That(read.PublicWebPresence, Is.False);
        Assert.That(await ReadAsync(again), Is.EqualTo(read).Using<PlanServiceIdentity>((a, b) =>
            a.PlanId == b.PlanId && a.QuotaBytes == b.QuotaBytes && a.PublicWebPresence == b.PublicWebPresence));
    }

    [Test]
    public async Task TheServiceSetsTheEmailAllowance_AndLeftOutItStays()
    {
        var set = await SetPlanAsync(Identities.Frodo.ToString(), "no-email", emailEnabled: false, emailAliasLimit: 0);
        Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var answer = await ReadAsync(set);
        Assert.That(answer.EmailEnabled, Is.False, "its own value wins over the host's default");
        Assert.That(answer.EmailAliasLimit, Is.EqualTo(0));

        await SetPlanAsync(Identities.Frodo.ToString(), "veterans", emailAliasLimit: 12);
        await SetPlanAsync(Identities.Frodo.ToString(), "another");

        var read = await ReadAsync(await SendAsync(HttpMethod.Get, $"identities/{Identities.Frodo}"));
        Assert.That(read.PlanId, Is.EqualTo("another"));
        Assert.That(read.EmailEnabled, Is.False);
        Assert.That(read.EmailAliasLimit, Is.EqualTo(12));
    }

    /// <summary>
    /// The names raven-hosting sends and reads, as they are on the wire
    /// </summary>
    [Test]
    public async Task TheEmailAllowanceIsNamedAsTheServiceNamesIt()
    {
        var response = await SendAsync(HttpMethod.Put, $"identities/{Identities.Frodo}/plan",
            "{\"planId\":\"veterans\",\"emailEnabled\":false,\"emailAliasLimit\":12}");

        Assert.That(await response.Content.ReadAsStringAsync(),
            Does.Contain("\"emailEnabled\":false").And.Contain("\"emailAliasLimit\":12"));
    }

    [Test]
    public async Task ANegativeAliasLimitIsRefused_AndChangesNothing()
    {
        var response = await SetPlanAsync(Identities.Frodo.ToString(), "nothing", emailAliasLimit: -1);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var read = await ReadAsync(await SendAsync(HttpMethod.Get, $"identities/{Identities.Frodo}"));
        Assert.That(read.PlanId, Is.EqualTo(DevPlan));
        Assert.That(read.EmailAliasLimit, Is.EqualTo(DefaultAliasLimit));
    }

    [Test]
    public async Task AnyPlanIdIsAccepted_ItIsTheServicesLabel()
    {
        var response = await SetPlanAsync(Identities.Frodo.ToString(), "a-plan-this-host-never-heard-of");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task AQuotaOfNothingIsRefused()
    {
        var response = await SetPlanAsync(Identities.Frodo.ToString(), "nothing", 0);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task AnIdentityNotOnThisHostIsNotFound()
    {
        Assert.That((await SendAsync(HttpMethod.Get, "identities/no-such-tenant.dotyou.cloud")).StatusCode,
            Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await SetPlanAsync("no-such-tenant.dotyou.cloud", "veterans")).StatusCode,
            Is.EqualTo(HttpStatusCode.NotFound));
    }

    [TestCase(null)]
    [TestCase("wrong-key")]
    public async Task WithoutTheKeyItIsUnauthorized(string? key)
    {
        var response = await SendAsync(HttpMethod.Get, $"identities/{Identities.Frodo}", key: key);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task OnAnIdentitysOwnDomainItIsNotThere()
    {
        var response = await SendAsync(HttpMethod.Get, $"identities/{Identities.Frodo}", origin: Identities.Frodo.ToString());

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    //

    private Task<HttpResponseMessage> SetPlanAsync(string domain, string planId, long? quotaBytes = null,
        bool? publicWebPresence = null, string? reference = null, bool? emailEnabled = null, int? emailAliasLimit = null) =>
        SendAsync(HttpMethod.Put, $"identities/{domain}/plan",
            OdinSystemSerializer.Serialize(new SetPlanServicePlanRequest
            {
                PlanId = planId, QuotaBytes = quotaBytes, PublicWebPresence = publicWebPresence,
                EmailEnabled = emailEnabled, EmailAliasLimit = emailAliasLimit, Reference = reference,
            }));

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? json = null,
        string? key = Key, string origin = ProvisioningDomain) => SendAsync(Host, method, path, json, key, origin);

    // A request to api/plans/v1/{path} on origin (the provisioning domain unless a test says otherwise)
    internal static async Task<HttpResponseMessage> SendAsync(OdinHost host, HttpMethod method, string path,
        string? json, string? key, string origin = ProvisioningDomain)
    {
        using var client = new HttpClient(host.Server.CreateHandler()) { BaseAddress = new Uri($"https://{origin}/") };
        var request = new HttpRequestMessage(method, $"api/plans/v1/{path}");
        if (key != null)
        {
            request.Headers.Add(PlanServiceApiPathConstants.ApiKeyHeader, key);
        }
        if (json != null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request);
    }

    private static async Task<PlanServiceIdentity> ReadAsync(HttpResponseMessage response) =>
        OdinSystemSerializer.Deserialize<PlanServiceIdentity>(await response.Content.ReadAsStringAsync())!;
}

/// <summary>
/// Without a plan service key the API is not there at all.
/// </summary>
[TestFixture]
public class PlanServiceApiOffTests : V2Fixture
{
    [Test]
    public async Task WithoutAKeyConfiguredItIsNotFound()
    {
        var response = await PlanServiceApiTests.SendAsync(Host, HttpMethod.Get, $"identities/{Identities.Frodo}", null, "anything");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }
}
