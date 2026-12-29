using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsClient;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Odin.Core.Dns;
using Odin.Core.Exceptions;
using Odin.Core.Storage.Concurrency;
using Odin.Core.Util;
using Odin.Core.Http;
using Odin.Services.Configuration;
using Odin.Services.Dns;
using Odin.Services.Dns.PowerDns;
using Odin.Services.Email.Dkim;
using Odin.Services.JobManagement;
using Odin.Services.Registry;
using Odin.Services.Registry.Registration;

namespace Odin.Services.Tests.Registry.Registration;

public class IdentityRegistrationServiceTest
{
    private readonly Mock<ILogger<IdentityRegistrationService>> _loggerMock = new();
    private readonly Mock<IIdentityRegistry> _registry = new();
    private readonly Mock<IDnsRestClient> _dnsRestClient = new();
    private readonly Mock<IDynamicHttpClientFactory> _httpClientFactory = new();
    private readonly Mock<IJobManager> _jobManager = new();

    // Shorthand for the typed-domain boundary in tests
    private static AsciiDomainName D(string domain) => new(domain);

    private IdentityRegistrationService CreateIdentityRegistrationService(OdinConfiguration configuration)
    {
        var authorativeDnsLookup = new AuthoritativeDnsLookup(new Mock<ILogger<AuthoritativeDnsLookup>>().Object, new LookupClient());
        var dnssecLookup = new DnssecLookup(
            new Mock<ILogger<DnssecLookup>>().Object, new LookupClient(), authorativeDnsLookup);
        var dnsLookupService = new DnsLookupService(
            new Mock<ILogger<DnsLookupService>>().Object, configuration, new LookupClient(), authorativeDnsLookup,
            dnssecLookup);

        return new IdentityRegistrationService(
            _loggerMock.Object,
            _registry.Object,
            configuration,
            _dnsRestClient.Object,
            _httpClientFactory.Object,
            dnsLookupService,
            _jobManager.Object,
            InvitationCodeClient(configuration),
            SignupGuard(configuration),
            new NodeLock());
    }

    private InvitationCodeServiceClient InvitationCodeClient(OdinConfiguration configuration)
    {
        return new InvitationCodeServiceClient(configuration, _httpClientFactory.Object,
            new Mock<ILogger<InvitationCodeServiceClient>>().Object);
    }

    private SignupGuardClient SignupGuard(OdinConfiguration configuration)
    {
        return new SignupGuardClient(InvitationCodeClient(configuration), configuration,
            new Mock<ILogger<SignupGuardClient>>().Object);
    }

    //

    private static OdinConfiguration ConfigurationWithInvitationCodes(
        List<string> invitationCodes,
        List<string> invitationCodesWithoutPublicWebPresence)
    {
        return new OdinConfiguration
        {
            Registry = new OdinConfiguration.RegistrySection
            {
                InvitationCodes = invitationCodes,
                InvitationCodesWithoutPublicWebPresence = invitationCodesWithoutPublicWebPresence,
            }
        };
    }

    //

    [Test]
    public async Task ItShouldValidateInvitationCodesFromBothConfiguredLists()
    {
        var configuration = ConfigurationWithInvitationCodes(["with-presence"], ["no-presence"]);
        var registration = CreateIdentityRegistrationService(configuration);

        Assert.That(await registration.IsInvitationCodeNeeded(), Is.True);

        Assert.That(await registration.IsValidInvitationCode("with-presence"), Is.True);
        Assert.That(await registration.IsValidInvitationCode("WITH-PRESENCE"), Is.True);
        Assert.That(await registration.IsValidInvitationCode("no-presence"), Is.True);
        Assert.That(await registration.IsValidInvitationCode("NO-PRESENCE"), Is.True);

        Assert.That(await registration.IsValidInvitationCode("wrong"), Is.False);
        Assert.That(await registration.IsValidInvitationCode(""), Is.False);
        Assert.That(await registration.IsValidInvitationCode(null!), Is.False);

        // 'rebuild' is no longer a hardcoded bypass; it must be configured to be valid
        Assert.That(await registration.IsValidInvitationCode("rebuild"), Is.False);
    }

    //

    [Test]
    public async Task ItShouldAllowAnyCodeWhenNoCodesAreConfigured()
    {
        var configuration = ConfigurationWithInvitationCodes([], []);
        var registration = CreateIdentityRegistrationService(configuration);

        Assert.That(await registration.IsInvitationCodeNeeded(), Is.False);
        Assert.That(await registration.IsValidInvitationCode("anything"), Is.True);
        Assert.That(await registration.IsValidInvitationCode(null!), Is.True);
        Assert.That(await registration.CodeGrantsPublicWebPresence(null!), Is.True);
    }

    //

    [Test]
    public async Task ItShouldResolvePublicWebPresenceFromInvitationCode()
    {
        var configuration = ConfigurationWithInvitationCodes(["with-presence"], ["no-presence"]);
        var registration = CreateIdentityRegistrationService(configuration);

        Assert.That(await registration.CodeGrantsPublicWebPresence("with-presence"), Is.True);
        Assert.That(await registration.CodeGrantsPublicWebPresence("no-presence"), Is.False);
        Assert.That(await registration.CodeGrantsPublicWebPresence("NO-PRESENCE"), Is.False);
        Assert.That(await registration.CodeGrantsPublicWebPresence("unknown"), Is.True);
    }

    //

    [Test]
    public async Task ItShouldRegisterIdentityWithPublicWebPresenceBasedOnInvitationCode()
    {
        var configuration = ConfigurationWithInvitationCodes(["with-presence"], ["no-presence"]);
        var registration = CreateIdentityRegistrationService(configuration);

        var capturedRequest = CaptureRegistration();

        await registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", "no-presence", null);
        Assert.That(capturedRequest(), Is.Not.Null);
        Assert.That(capturedRequest()!.EnablePublicWebPresence, Is.False);

        await registration.CreateIdentityOnDomainAsync(D("sam.example.com"), "sam@example.com", "with-presence", null);
        Assert.That(capturedRequest()!.EnablePublicWebPresence, Is.True);
    }

    // Invitation codes from the invitation-code service, homebase-id/raven-hosting (#1908)

    private const string ServiceCode = "K7QX-M2PD-9FHW";

    private sealed class StubInvitationCodeService : HttpMessageHandler
    {
        public readonly List<string> Calls = [];
        public IEnumerable<string> Paths => Calls.Select(c => c.Split(' ')[0]);
        public readonly List<string> Bodies = [];
        public bool Used = true;
        public bool Unreachable;

        // The sign-up guard: what it says to check and request, whether the pass is good, and whether it is down
        public string GuardAnswer = "pass";
        public bool GoodPass = true;
        public bool GuardUnreachable;
        public bool CodesUnreachable;

        // The plan someone without a code starts on; null is a service that names none
        public object? StartPlan;

        // Whether a code is required; null is a service from before there was a switch for it
        public bool? CodeRequired;

        // The plan on the used code. SendPlanId false answers like a service from before plans, with no
        // planId field at all; true sends PlanId, null included.
        public bool SendPlanId;
        public string? PlanId;

        // What the plan gives, sent only when set: a service from before plans on the registration sends none
        public long? QuotaBytes;
        public bool? PublicWebPresence;
        public bool? EmailEnabled;
        public int? EmailAliasLimit;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Unreachable)
            {
                throw new HttpRequestException("connection refused");
            }

            var path = request.RequestUri!.AbsolutePath;
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Calls.Add($"{path} {request.Headers.GetValues("Odin-Api-Key").Single()}");
            Bodies.Add(body);
            if (path.StartsWith("/api/v1/signup-guard/") ? GuardUnreachable : CodesUnreachable)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request };
            }
            if (path == GuardPath + "invitation-code" && CodeRequired == null)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
            }
            object answer = path switch
            {
                "/api/v1/invitation-codes/validate" => new { valid = body.Contains(ServiceCode) },
                "/api/v1/invitation-codes/use" => Used
                    ? new { used = true, code = UsedCode() }
                    : new { used = false, code = (object?)null },
                "/api/v1/signup-guard/check" => CodeRequired == null
                    ? new { answer = GuardAnswer }
                    : new { answer = GuardAnswer, codeRequired = CodeRequired },
                "/api/v1/signup-guard/request" => GuardAnswer == "pass"
                    ? new { answer = GuardAnswer, passId = "pass-1", expiresAt = 1234L }
                    : new { answer = GuardAnswer },
                "/api/v1/signup-guard/validate" => new { valid = GoodPass },
                "/api/v1/signup-guard/use" => new
                {
                    used = GoodPass, plan = body.Contains("\"withoutCode\":true") ? StartPlan : null,
                },
                "/api/v1/signup-guard/invitation-code" => new { required = CodeRequired },
                _ => new { }
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer) };
        }

        private Dictionary<string, object?> UsedCode()
        {
            var code = new Dictionary<string, object?>
            {
                ["code"] = ServiceCode, ["owner"] = "sam.example.com", ["source"] = "spring",
                ["enablePublicWebPresence"] = false,
            };
            if (SendPlanId)
            {
                code["planId"] = PlanId;
            }
            if (QuotaBytes != null)
            {
                code["quotaBytes"] = QuotaBytes;
            }
            if (PublicWebPresence != null)
            {
                code["publicWebPresence"] = PublicWebPresence;
            }
            if (EmailEnabled != null)
            {
                code["emailEnabled"] = EmailEnabled;
            }
            if (EmailAliasLimit != null)
            {
                code["emailAliasLimit"] = EmailAliasLimit;
            }
            return code;
        }
    }

    private void NoExistingRegistration()
    {
        _registry.Setup(r => r.GetAsync(It.IsAny<string>())).ReturnsAsync((IdentityRegistration?)null!);
    }

    // No identity registered yet; returns what the next registration was asked to store
    private Func<IdentityRegistrationRequest?> CaptureRegistration()
    {
        IdentityRegistrationRequest? captured = null;
        NoExistingRegistration();
        _registry.Setup(r => r.AddRegistration(It.IsAny<IdentityRegistrationRequest>()))
            .Callback<IdentityRegistrationRequest>(r => captured = r)
            .ReturnsAsync(Guid.NewGuid());
        return () => captured;
    }

    private StubInvitationCodeService UseInvitationCodeService()
    {
        var service = new StubInvitationCodeService();
        _httpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>(), It.IsAny<Action<ClientHandlerConfig>?>()))
            .Returns(() => new HttpClient(service, disposeHandler: false));
        return service;
    }

    private static OdinConfiguration ConfigurationWithInvitationCodeService(List<string>? configuredCodes = null,
        string url = "https://invitations.example.com", string key = "signup-key")
    {
        return new OdinConfiguration
        {
            Registry = new OdinConfiguration.RegistrySection
            {
                InvitationCodes = configuredCodes ?? [],
                InvitationCodeServiceUrl = url,
                InvitationCodeServiceApiKey = key,
                ProvisioningDomain = "provisioning.example.com",
                ManagedDomainApexes = [new() { Apex = "homebase.example", PrefixLabels = ["name"] }],
            }
        };
    }

    [Test]
    public async Task ItShouldNeedAndValidateCodesThroughTheService()
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());

        Assert.That(await registration.IsInvitationCodeNeeded(), Is.True);
        Assert.That(await registration.IsValidInvitationCode(ServiceCode), Is.True);
        Assert.That(await registration.IsValidInvitationCode("ZZZZ-ZZZZ-ZZZZ"), Is.False);
        Assert.That(await registration.IsValidInvitationCode(""), Is.False);
        Assert.That(service.Calls, Has.All.EndsWith(" signup-key"));

        // Not the same as a bad code: the visitor is told to try again
        service.Unreachable = true;
        Assert.ThrowsAsync<OdinRetryLaterException>(() => registration.IsValidInvitationCode(ServiceCode));
    }

    [Test]
    public async Task ItShouldNotAskTheServiceAboutConfiguredCodes()
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService(["configured"]));

        Assert.That(await registration.IsValidInvitationCode("configured"), Is.True);
        Assert.That(service.Calls, Is.Empty);
    }

    [Test]
    public async Task ItShouldUseTheCodeAndStoreWhatItCarries()
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());

        var capturedRequest = CaptureRegistration();

        await registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", "k7qx m2pd 9fhw", null);

        Assert.That(service.Paths, Is.EqualTo(new[] { GuardPath + "use", "/api/v1/invitation-codes/use" }));
        // Who is signing up goes with the use, so the service can say who used the code
        Assert.That(service.Bodies[1], Does.Contain("\"identity\":\"frodo.example.com\""));
        Assert.That(capturedRequest()!.Invitation, Is.EqualTo(new RegistrationInvitation(ServiceCode, "sam.example.com", "spring")));
        // The code's older enablePublicWebPresence (false here) is ignored: only the plan's publicWebPresence counts
        Assert.That(capturedRequest()!.EnablePublicWebPresence, Is.True);
    }

    [Test]
    public async Task ItShouldStoreWhatTheCodesPlanGives()
    {
        var service = UseInvitationCodeService();
        service.SendPlanId = true;
        service.PlanId = "free-1gb";
        service.QuotaBytes = 1_073_741_824;
        service.PublicWebPresence = false;
        service.EmailEnabled = true;
        service.EmailAliasLimit = 5;
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());

        var capturedRequest = CaptureRegistration();

        await registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", ServiceCode, null);

        Assert.That(capturedRequest()!.PlanId, Is.EqualTo("free-1gb"));
        Assert.That(capturedRequest()!.QuotaBytes, Is.EqualTo(1_073_741_824));
        Assert.That(capturedRequest()!.EnablePublicWebPresence, Is.False);
        Assert.That(capturedRequest()!.EmailEnabled, Is.True);
        Assert.That(capturedRequest()!.EmailAliasLimit, Is.EqualTo(5));
    }

    [Test]
    public async Task ItShouldStoreThatTheCodesPlanHasNoEmail()
    {
        var service = UseInvitationCodeService();
        service.EmailEnabled = false;
        service.EmailAliasLimit = 0;
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());
        var capturedRequest = CaptureRegistration();

        await registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", ServiceCode, null);

        Assert.That(capturedRequest()!.EmailEnabled, Is.False, "stored, so it wins over the host's default");
        Assert.That(capturedRequest()!.EmailAliasLimit, Is.EqualTo(0));
    }

    [Test]
    public async Task ItShouldNotStoreANegativeAliasLimit()
    {
        var service = UseInvitationCodeService();
        service.EmailAliasLimit = -1;
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());
        var capturedRequest = CaptureRegistration();

        await registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", ServiceCode, null);

        Assert.That(capturedRequest()!.EmailAliasLimit, Is.Null);
    }

    [Test]
    public async Task ACodeWithoutWhatItsPlanGivesLeavesTheDefaults()
    {
        var service = UseInvitationCodeService();
        service.SendPlanId = true;
        service.PlanId = "free-1gb";
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());

        var capturedRequest = CaptureRegistration();

        await registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", ServiceCode, null);

        Assert.That(capturedRequest()!.QuotaBytes, Is.Null, "the host's default quota");
        Assert.That(capturedRequest()!.EnablePublicWebPresence, Is.True, "as signup without a plan gives");
        Assert.That(capturedRequest()!.EmailEnabled, Is.Null, "the host's default");
        Assert.That(capturedRequest()!.EmailAliasLimit, Is.Null, "the host's default");
    }

    [TestCase(true, "pro-100gb", "pro-100gb", Description = "the code's plan")]
    [TestCase(true, null, null, Description = "a code without a plan")]
    [TestCase(false, null, null, Description = "an older service sends no planId at all")]
    public async Task ItShouldGiveTheIdentityOnlyTheCodesPlan(bool sendPlanId, string? codePlan, string? expectedPlan)
    {
        var service = UseInvitationCodeService();
        service.SendPlanId = sendPlanId;
        service.PlanId = codePlan;
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());

        var capturedRequest = CaptureRegistration();

        await registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", ServiceCode, null);

        Assert.That(capturedRequest()!.PlanId, Is.EqualTo(expectedPlan));
    }

    [Test]
    public async Task ItShouldGiveAConfiguredCodeNoPlan()
    {
        var service = UseInvitationCodeService();
        service.SendPlanId = true;
        service.PlanId = "pro-100gb";
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService(["configured"]));

        var capturedRequest = CaptureRegistration();

        await registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", "configured", null);

        Assert.That(capturedRequest()!.PlanId, Is.Null);
        Assert.That(service.Calls, Has.None.Contain("invitation-codes"));
    }

    [TestCase("https://invites.example.com", "key", true)]
    [TestCase("http://127.0.0.1:8090", "key", true)]
    [TestCase("http://localhost:8090", "key", true)]
    [TestCase("http://invites.example.com", "key", false)]
    [TestCase("https://invites.example.com", "", false)]
    [TestCase("", "key", false)]
    public void TheServiceIsOnlyUsedWhenConfiguredSafely(string url, string key, bool enabled)
    {
        var configuration = ConfigurationWithInvitationCodeService(url: url, key: key);
        Assert.That(InvitationCodeClient(configuration).IsEnabled, Is.EqualTo(enabled));
    }

    [TestCase("K7QX-M2PD-9FHW", true)]
    [TestCase("k7qx m2pd 9fhw", true)]
    [TestCase("K7QXM2PD9FHO", true)] // O reads as 0
    [TestCase("K7QX-M2PD-9FH", false)]
    [TestCase("K7QX-M2PD-9FHWX", false)]
    [TestCase("K7QX-M2PD-9FHU", false)] // U is not in the alphabet
    [TestCase("K7QX_M2PD_9FHW", false)]
    [TestCase("K7QX-M2PD-9FHW------------------------", false)] // too long, though only 12 count
    [TestCase("", false)]
    public void ItShouldRecognizeTheShapeOfACode(string input, bool looksLikeCode)
    {
        Assert.That(InvitationCodeServiceClient.LooksLikeCode(input), Is.EqualTo(looksLikeCode));
    }

    [Test]
    public async Task ItShouldNotCallTheServiceForInputThatCannotBeACode()
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());

        Assert.That(await registration.IsValidInvitationCode("not a code"), Is.False);
        Assert.That(await registration.IsValidInvitationCode(new string('A', 5000)), Is.False);
        Assert.That(await registration.IsInvitationCodeWorthUsing("not a code"), Is.False);
        Assert.That(service.Calls, Is.Empty);
    }

    [Test]
    public async Task ItShouldNotValidateAServiceCodeItIsAboutToUse()
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService(["configured"]));

        Assert.That(await registration.IsInvitationCodeWorthUsing(ServiceCode), Is.True);
        Assert.That(await registration.IsInvitationCodeWorthUsing("configured"), Is.True);
        Assert.That(service.Calls, Is.Empty);
    }

    [TestCase(false, false, Description = "no uses left")]
    [TestCase(true, true, Description = "service down")]
    public void ItShouldRefuseTheCodeWithoutRegistering(bool used, bool unreachable)
    {
        var service = UseInvitationCodeService();
        service.Used = used;
        service.Unreachable = unreachable;
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());
        NoExistingRegistration();
        _registry.Invocations.Clear(); // the mock is shared by the fixture's tests

        Assert.That(async () =>
                await registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", ServiceCode, null),
            unreachable ? Throws.InstanceOf<OdinRetryLaterException>() : Throws.InstanceOf<OdinClientException>());
        _registry.Verify(r => r.AddRegistration(It.IsAny<IdentityRegistrationRequest>()), Times.Never);
    }

    [Test]
    public void ItShouldGiveTheUseBackWhenRegistrationFails()
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());
        NoExistingRegistration();
        _registry.Setup(r => r.AddRegistration(It.IsAny<IdentityRegistrationRequest>()))
            .ThrowsAsync(new OdinSystemException("disk full"));

        Assert.ThrowsAsync<OdinSystemException>(() =>
            registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", ServiceCode, null));
        Assert.That(service.Paths,
            Is.EquivalentTo(new[]
            {
                GuardPath + "use", "/api/v1/invitation-codes/use", GuardPath + "undo-use", "/api/v1/invitation-codes/undo-use",
            }),
            "also without a pass: the service counts the identity as made until it hears otherwise");
        Assert.That(service.Bodies.Skip(2), Has.All.Contain("frodo.example.com"), "whose signup failed");
    }

    //

    [Test]
    public async Task ItShouldNotDeleteWhatAnotherSignupForTheSameNameJustMade()
    {
        _registry.Invocations.Clear();
        UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService(["configured"]));
        IdentityRegistration? made = null;
        var adding = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        _registry.Setup(r => r.GetAsync(It.IsAny<string>())).ReturnsAsync(() => made);
        _registry.Setup(r => r.AddRegistration(It.IsAny<IdentityRegistrationRequest>())).Returns(async () =>
        {
            if (!adding.TrySetResult())
            {
                throw new OdinSystemException("the name is unique");
            }
            await finish.Task;
            made = new IdentityRegistration();
            return Guid.NewGuid();
        });

        var first = registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", "configured", null);
        await adding.Task;
        var second = registration.CreateIdentityOnDomainAsync(D("Frodo.example.com"), "frodo@example.com", "configured", null);
        Assert.That(second.IsCompleted, Is.False, "it waits for the first");
        finish.SetResult();

        await first;
        Assert.ThrowsAsync<OdinSystemException>(() => second);
        _registry.Verify(r => r.DeleteRegistration(It.IsAny<string>()), Times.Never);
    }

    //

    private const string GuardPath = "/api/v1/signup-guard/";

    private Task<Guid> CreateWithPassAsync(IdentityRegistrationService registration, string code = "configured") =>
        registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", code, "pass-1");

    [Test]
    public async Task WithoutTheServiceEveryoneMaySignUpAndNothingIsAsked()
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodes([], []));
        CaptureRegistration();

        Assert.That(await registration.CheckSignupAsync("203.0.113.7", null), Is.EqualTo(new SignupCheck(SignupAnswer.Pass, false, false)));
        Assert.That(await registration.RequestSignupPassAsync(D("frodo.example.com"), "203.0.113.7", null, null),
            Is.EqualTo(new SignupPass(SignupAnswer.Pass)));
        await registration.AssertSignupPassAsync(D("frodo.example.com"), null);
        await registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", null!, null);
        Assert.That(service.Calls, Is.Empty);
    }

    [TestCase("pass", SignupAnswer.Pass)]
    [TestCase("busy", SignupAnswer.Busy)]
    [TestCase("later", SignupAnswer.Later)]
    [TestCase("something new", SignupAnswer.Unavailable)]
    public async Task ItShouldTellTheVisitorWhatTheGuardSays(string answer, SignupAnswer expected)
    {
        var service = UseInvitationCodeService();
        service.GuardAnswer = answer;
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());

        Assert.That((await registration.CheckSignupAsync("203.0.113.7", null)).Answer, Is.EqualTo(expected));
        Assert.That(service.Bodies.Single(), Does.Contain("203.0.113.7").And.Contain("provisioning.example.com"));
        var pass = await registration.RequestSignupPassAsync(D("frodo.example.com"), "203.0.113.7", null, ServiceCode);
        Assert.That(pass.Answer, Is.EqualTo(expected));
        Assert.That(pass.PassId, Is.EqualTo(expected == SignupAnswer.Pass ? "pass-1" : null));
    }

    [TestCase(ServiceCode, true)]
    [TestCase("configured", false)]
    public async Task OnlyAServiceCodeIsToldToTheGuard(string code, bool told)
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService(["configured"]));

        await registration.RequestSignupPassAsync(D("frodo.example.com"), "203.0.113.7", null, code);
        Assert.That(service.Bodies.Single().Contains(code), Is.EqualTo(told));
    }

    [TestCase("homebase.example", true, false, Description = "a managed apex itself")]
    [TestCase("frodo.homebase.example", true, true)]
    [TestCase("a.b.homebase.example", true, false, Description = "too many labels for the apex")]
    [TestCase("frodo.example.com", true, true)]
    [TestCase("frodo.example.com", false, false, Description = "taken")]
    public async Task ItShouldSayWhetherANameCouldStillBecomeAnIdentity(string domain, bool free, bool expected)
    {
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());
        _registry.Setup(r => r.CanAddNewRegistration(domain)).ReturnsAsync(free);
        Assert.That(await registration.CanSignUpWithAsync(D(domain)), Is.EqualTo(expected));
    }

    [TestCase("frodo.homebase.example", false)]
    [TestCase("frodo.example.com", true)]
    public async Task ItShouldSayWhetherTheNameIsTheVisitorsOwnDomain(string domain, bool ownDomain)
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());

        await registration.RequestSignupPassAsync(D(domain), "203.0.113.7", "pass-1", null);
        var body = System.Text.Json.Nodes.JsonNode.Parse(service.Bodies.Single())!;
        Assert.That((bool)body["ownDomain"]!, Is.EqualTo(ownDomain));
        Assert.That((string?)body["passId"], Is.EqualTo("pass-1"));
        Assert.That((string?)body["domain"], Is.EqualTo(domain));
    }

    [Test]
    public async Task ItShouldRefuseABadPassAndSayWhenTheGuardIsDown()
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());
        await registration.AssertSignupPassAsync(D("frodo.example.com"), "pass-1");

        service.GoodPass = false;
        var refused = Assert.ThrowsAsync<OdinClientException>(() => registration.AssertSignupPassAsync(D("frodo.example.com"), "pass-1"));
        Assert.That(refused!.ErrorCode, Is.EqualTo(OdinClientErrorCode.SignupPassNotValid));
        // A pass is good only on the host it was given for
        Assert.That(service.Bodies, Has.All.Contain("\"server\":\""));

        service.GuardUnreachable = true;
        var e = Assert.ThrowsAsync<OdinRetryLaterException>(() => registration.AssertSignupPassAsync(D("frodo.example.com"), "pass-1"));
        Assert.That(e!.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That((await registration.CheckSignupAsync("203.0.113.7", null)).Answer, Is.EqualTo(SignupAnswer.Unavailable));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ItShouldNotRegisterNorUseTheCodeWithoutAGoodPass(bool unreachable)
    {
        var service = UseInvitationCodeService();
        service.GoodPass = false;
        service.GuardUnreachable = unreachable;
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());
        NoExistingRegistration();
        _registry.Invocations.Clear();

        Assert.That(async () => await CreateWithPassAsync(registration, ServiceCode), Throws.InstanceOf<OdinException>());
        _registry.Verify(r => r.AddRegistration(It.IsAny<IdentityRegistrationRequest>()), Times.Never);
        // With no answer the pass may have been used without us hearing so, so it is given back too
        Assert.That(service.Paths, Is.EqualTo(unreachable
            ? new[] { GuardPath + "use", GuardPath + "undo-use" }
            : [GuardPath + "use"]));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ACodeThatIsRefusedOrCannotBeAskedAboutGivesThePassBack(bool unreachable)
    {
        var service = UseInvitationCodeService();
        service.Used = false;
        service.CodesUnreachable = unreachable;
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService());
        NoExistingRegistration();

        Assert.That(async () => await CreateWithPassAsync(registration, ServiceCode),
            unreachable ? Throws.InstanceOf<OdinRetryLaterException>() : Throws.InstanceOf<OdinClientException>());
        Assert.That(async () => await registration.IsValidInvitationCode(ServiceCode),
            unreachable ? Throws.InstanceOf<OdinRetryLaterException>() : Is.True);
        Assert.That(service.Paths.Take(3), Is.EqualTo(new[] { GuardPath + "use", "/api/v1/invitation-codes/use", GuardPath + "undo-use" }));
    }

    [Test]
    public async Task ItShouldUseThePassAndGiveItBackWhenRegistrationFails()
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService(["configured"]));
        CaptureRegistration();
        await CreateWithPassAsync(registration);
        Assert.That(service.Paths, Is.EqualTo(new[] { GuardPath + "use" }));

        _registry.Setup(r => r.AddRegistration(It.IsAny<IdentityRegistrationRequest>()))
            .ThrowsAsync(new OdinSystemException("disk full"));
        Assert.ThrowsAsync<OdinSystemException>(() => CreateWithPassAsync(registration));
        Assert.That(service.Paths.Skip(1), Is.EqualTo(new[] { GuardPath + "use", GuardPath + "undo-use" }));
    }

    //

    [TestCase(null, true)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    public async Task ItShouldNeedACodeUnlessTheServiceSaysNot(bool? required, bool needed)
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService(["configured"]));
        service.CodeRequired = required;
        Assert.That(await registration.CheckSignupAsync("203.0.113.7", null), Is.EqualTo(new SignupCheck(SignupAnswer.Pass, needed, true)));
        Assert.That(service.Calls, Has.Count.EqualTo(1), "the page waits for one call only");
        Assert.That(await registration.IsInvitationCodeNeeded(), Is.EqualTo(needed));
        Assert.That(await registration.IsValidInvitationCode(" "), Is.EqualTo(!needed));
        Assert.That(await registration.IsInvitationCodeWorthUsing(null!), Is.EqualTo(!needed));

        // One that is entered is checked all the same
        Assert.That(await registration.IsValidInvitationCode("AAAA-BBBB-CCCC"), Is.False);
        Assert.That(await registration.IsValidInvitationCode(ServiceCode), Is.True);
        Assert.That(await registration.IsValidInvitationCode("configured"), Is.True);
    }

    [Test]
    public void ItShouldNotLetAnyoneInWithoutACodeWhenTheServiceIsDown()
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService([]));
        service.CodeRequired = false;
        service.GuardUnreachable = true;
        Assert.ThrowsAsync<OdinRetryLaterException>(registration.IsInvitationCodeNeeded);
        Assert.ThrowsAsync<OdinRetryLaterException>(() => registration.IsValidInvitationCode(null!));
    }

    [Test]
    public async Task ItShouldGiveNoPublicWebPresenceToASignupWithoutACode()
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService(["configured"]));
        service.CodeRequired = false;
        var captured = CaptureRegistration();

        await registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", "", "pass-1");
        Assert.That(captured()!.EnablePublicWebPresence, Is.False);
        Assert.That(captured()!.PlanId, Is.Null);
        Assert.That(captured()!.Invitation, Is.Null);

        await registration.CreateIdentityOnDomainAsync(D("sam.example.com"), "sam@example.com", "configured", "pass-1");
        Assert.That(captured()!.EnablePublicWebPresence, Is.True);
    }

    [TestCase("", true)]
    [TestCase("configured", false)]
    public void ItShouldSayWhetherThereWasACodeWhenRegistrationFails(string code, bool withoutCode)
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService(["configured"]));
        NoExistingRegistration();
        _registry.Setup(r => r.AddRegistration(It.IsAny<IdentityRegistrationRequest>()))
            .ThrowsAsync(new OdinSystemException("disk full"));

        Assert.ThrowsAsync<OdinSystemException>(() => CreateWithPassAsync(registration, code));
        Assert.That(service.Paths, Is.EqualTo(new[] { GuardPath + "use", GuardPath + "undo-use" }));
        Assert.That(service.Bodies, Has.All.Contain($"\"withoutCode\":{(withoutCode ? "true" : "false")}"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ItShouldStartASignupWithoutACodeOnThePlanTheServiceSays(bool publicWebPresence)
    {
        var service = UseInvitationCodeService();
        var registration = CreateIdentityRegistrationService(ConfigurationWithInvitationCodeService(["configured"]));
        service.CodeRequired = false;
        service.StartPlan = new { planId = "free", quotaBytes = 5368709120, publicWebPresence, emailEnabled = true, emailAliasLimit = 2 };
        var captured = CaptureRegistration();

        await registration.CreateIdentityOnDomainAsync(D("frodo.example.com"), "frodo@example.com", " ", "pass-1");
        Assert.That(captured()!.PlanId, Is.EqualTo("free"));
        Assert.That(captured()!.QuotaBytes, Is.EqualTo(5368709120));
        Assert.That(captured()!.EnablePublicWebPresence, Is.EqualTo(publicWebPresence));
        Assert.That(captured()!.EmailEnabled, Is.True);
        Assert.That(captured()!.EmailAliasLimit, Is.EqualTo(2));

        await registration.CreateIdentityOnDomainAsync(D("sam.example.com"), "sam@example.com", "configured", "pass-1");
        Assert.That(captured()!.PlanId, Is.Null, "a code of this host's own configuration gives none, as before");
        Assert.That(captured()!.EmailEnabled, Is.Null);
        Assert.That(captured()!.EmailAliasLimit, Is.Null);
    }

    //

    public enum Resolver
    {
        Authoritative,
        External
    };

    //

    [Test, Explicit]
    [TestCase("yagni.dk", Resolver.Authoritative, "135.181.203.146", "identity-host-1.ravenhosting.cloud", true, DnsLookupRecordStatus.Success, DnsLookupRecordStatus.DomainOrRecordNotFound, DnsLookupRecordStatus.Success)]
    [TestCase("yagni.dk", Resolver.External, "135.181.203.146", "identity-host-1.ravenhosting.cloud", true, DnsLookupRecordStatus.Success, DnsLookupRecordStatus.DomainOrRecordNotFound, DnsLookupRecordStatus.Success)]
    public async Task ItShouldGetAuthoritativeDnsStatus(
        string domain,
        Resolver resolver,
        string apexARecord,
        string apexAliasRecord,
        bool success,
        DnsLookupRecordStatus apexARecordStatus,
        DnsLookupRecordStatus apexAliasRecordStatus,
        DnsLookupRecordStatus cnameRecordStatus)
    {
        var (resolved, dnsConfigs) = await GetDnsStatus(resolver, domain, apexARecord, apexAliasRecord);
        Assert.That(resolved, Is.EqualTo(success));

        {
            var record = dnsConfigs.First(x => x is { Name: "", Type: "A" });
            Assert.That(record.Status, Is.EqualTo(apexARecordStatus));
        }
        {
            var record = dnsConfigs.First(x => x is { Name: "", Type: "ALIAS" });
            Assert.That(record.Status, Is.EqualTo(apexAliasRecordStatus));
        }
        {
            var record = dnsConfigs.First(x => x is { Name: DnsConfigurationSet.PrefixCertApi });
            Assert.That(record.Status, Is.EqualTo(cnameRecordStatus));
        }
        {
            var record = dnsConfigs.First(x => x is { Name: DnsConfigurationSet.PrefixFile });
            Assert.That(record.Status, Is.EqualTo(cnameRecordStatus));
        }
    }

    //

    private async Task<(bool, List<DnsConfig>)> GetDnsStatus(Resolver resolver, string domain, string apexARecord, string apexAliasRecord)
    {
        var configuration = new OdinConfiguration
        {
            Registry = new OdinConfiguration.RegistrySection
            {
                DnsConfigurationSet = new DnsConfigurationSet(apexARecord, apexAliasRecord),
                ManagedDomainApexes = new List<OdinConfiguration.RegistrySection.ManagedDomainApex>
                {
                    new()
                    {
                        Apex = "demo.rocks",
                        PrefixLabels = new List<string>
                        {
                            "First name", "Last name"
                        }
                    }
                },
                DnsResolvers = new List<string> {"1.1.1.1", "8.8.8.8", "9.9.9.9", "208.67.222.222"}
            }
        };

        var registration = CreateIdentityRegistrationService(configuration);

        if (resolver == Resolver.Authoritative)
        {
            return await registration.GetAuthoritativeDomainDnsStatus(D(domain), CancellationToken.None);
        }

        return await registration.GetExternalDomainDnsStatus(D(domain), CancellationToken.None);
    }

    //
    // Own-domain zone lifecycle
    //

    private static OdinConfiguration ConfigurationWithZoneHosting(bool configured = true)
    {
        return new OdinConfiguration
        {
            Registry = new OdinConfiguration.RegistrySection
            {
                PowerDnsApiKey = configured ? "top-secret" : "",
                DnsConfigurationSet = new DnsConfigurationSet(
                    "131.164.170.62",
                    "identity-host.example",
                    configured ? ["ns1.example", "ns2.example"] : [],
                    "admin@example.com"),
                ManagedDomainApexes =
                [
                    new() { Apex = "demo.rocks", PrefixLabels = ["First name", "Last name"] }
                ],
            }
        };
    }

    [Test]
    public async Task ItShouldSkipZoneCreationWhenZoneHostingIsNotConfigured()
    {
        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting(configured: false));

        Assert.That(registration.CanHostOwnDomainZones, Is.False);
        var result = await registration.CreateOwnDomainZone(D("frodo.example.com"));

        Assert.That(result, Is.EqualTo(CreateOwnDomainZoneResult.NotConfigured));
        _dnsRestClient.VerifyNoOtherCalls();
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldCreateZoneWithNameserversAndRecordsForOwnDomain()
    {
        _dnsRestClient.Invocations.Clear();
        _dnsRestClient.Setup(c => c.ZoneExists("frodo.example.com.")).ReturnsAsync(false);
        // Domain-control proof: an identity is registered for the domain
        _registry.Setup(r => r.GetAsync("frodo.example.com")).ReturnsAsync(new IdentityRegistration());

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());

        Assert.That(registration.CanHostOwnDomainZones, Is.True);
        var result = await registration.CreateOwnDomainZone(D("frodo.example.com"));
        Assert.That(result, Is.EqualTo(CreateOwnDomainZoneResult.Created));

        _dnsRestClient.Verify(c => c.CreateZone(
            "frodo.example.com.",
            It.Is<string[]>(ns => ns.SequenceEqual(new[] { "ns1.example.", "ns2.example." })),
            "admin@example.com"), Times.Once);
        // Apex A record (empty name = apex), capi + file CNAMEs; no ALIAS, no NS rrset calls
        _dnsRestClient.Verify(c => c.CreateARecords(
            "frodo.example.com.", "", It.Is<IEnumerable<string>>(v => v.Single() == "131.164.170.62")), Times.Once);
        _dnsRestClient.Verify(c => c.CreateCnameRecords(
            "frodo.example.com.", "capi", "identity-host.example."), Times.Once);
        _dnsRestClient.Verify(c => c.CreateCnameRecords(
            "frodo.example.com.", "file", "identity-host.example."), Times.Once);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldNotRecreateAnExistingZone()
    {
        _dnsRestClient.Invocations.Clear();
        _dnsRestClient.Setup(c => c.ZoneExists("frodo.example.com.")).ReturnsAsync(true);
        _registry.Setup(r => r.GetAsync("frodo.example.com")).ReturnsAsync(new IdentityRegistration());

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());
        var result = await registration.CreateOwnDomainZone(D("frodo.example.com"));
        Assert.That(result, Is.EqualTo(CreateOwnDomainZoneResult.Created));

        _dnsRestClient.Verify(c => c.CreateZone(
            It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<string>()), Times.Never);
        // Records are still (re)placed so re-running converges
        _dnsRestClient.Verify(c => c.CreateARecords(
            "frodo.example.com.", "", It.IsAny<IEnumerable<string>>()), Times.Once);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public void ItShouldRefuseZoneCreationForManagedDomains()
    {
        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());

        Assert.ThrowsAsync<Odin.Core.Exceptions.OdinSystemException>(
            () => registration.CreateOwnDomainZone(D("frodo.baggins.demo.rocks")));
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldNotOfferManagedDomainsAsOwnDomains()
    {
        // The UI's availability check and the create-own-domain-zone endpoint's guard both
        // run through IsOwnDomainAvailable - managed apexes and their subdomains must be
        // rejected there, before any zone logic is reached
        _registry.Setup(r => r.CanAddNewRegistration(It.IsAny<string>())).ReturnsAsync(true);
        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());

        Assert.That(await registration.IsOwnDomainAvailable(D("demo.rocks")), Is.False);
        Assert.That(await registration.IsOwnDomainAvailable(D("frodo.baggins.demo.rocks")), Is.False);
        Assert.That(await registration.IsOwnDomainAvailable(D("FRODO.BAGGINS.DEMO.ROCKS")), Is.False);
        Assert.That(await registration.IsOwnDomainAvailable(D("frodo.example.com")), Is.True);
    }

    [Test]
    public async Task ItShouldRefuseAZoneThatAlreadyExistsWithForeignRecords()
    {
        // Shared-PowerDNS scenario: michael.seifert.page is delegated to ns1/ns2 and its
        // zone serves a LIVE identity in another environment (different apex A). This
        // environment has no registration for it, and both environments answer to the same
        // nameserver names, so the delegation proof is ambiguous ("proven" here via a
        // mocked lookup service). The zone must be refused untouched - repopulating it
        // would hijack the other environment's identity.
        _dnsRestClient.Invocations.Clear();
        _dnsRestClient.Setup(c => c.ZoneExists("michael.seifert.page.")).ReturnsAsync(true);
        _dnsRestClient.Setup(c => c.GetZone("michael.seifert.page.")).ReturnsAsync(
            new Odin.Services.Dns.PowerDns.ZoneWithRecords
            {
                rrsets =
                [
                    new()
                    {
                        name = "michael.seifert.page.", type = "A",
                        records = [new() { content = "203.0.113.99" }] // the OTHER environment's ingress
                    }
                ]
            });
        // The other environment's registration is invisible to this environment's registry
        _registry.Setup(r => r.GetAsync("michael.seifert.page")).ReturnsAsync((IdentityRegistration?)null!);

        var dnsLookupService = new Mock<IDnsLookupService>();
        dnsLookupService
            .Setup(s => s.IsDomainDelegatedToUsAsync(D("michael.seifert.page"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true); // shared nameserver identity: delegation looks like ours

        var registration = new IdentityRegistrationService(
            _loggerMock.Object,
            _registry.Object,
            ConfigurationWithZoneHosting(),
            _dnsRestClient.Object,
            _httpClientFactory.Object,
            dnsLookupService.Object,
            _jobManager.Object,
            InvitationCodeClient(ConfigurationWithZoneHosting()),
            SignupGuard(ConfigurationWithZoneHosting()),
            new NodeLock());

        var result = await registration.CreateOwnDomainZone(D("michael.seifert.page"));

        Assert.That(result, Is.EqualTo(CreateOwnDomainZoneResult.ZoneAlreadyHosted));
        _dnsRestClient.Verify(c => c.CreateZone(
            It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<string>()), Times.Never);
        _dnsRestClient.Verify(c => c.CreateARecords(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>>()), Times.Never);
        _dnsRestClient.Verify(c => c.CreateCnameRecords(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldTreatAnExistingZoneWithOurRecordsAsOurs()
    {
        // Normal same-environment flow: Validate created the zone earlier (apex A already
        // ours), identity not yet registered - a second Validate must succeed, not refuse
        _dnsRestClient.Invocations.Clear();
        _dnsRestClient.Setup(c => c.ZoneExists("frodo.example.com.")).ReturnsAsync(true);
        _dnsRestClient.Setup(c => c.GetZone("frodo.example.com.")).ReturnsAsync(
            new Odin.Services.Dns.PowerDns.ZoneWithRecords
            {
                rrsets =
                [
                    new()
                    {
                        name = "frodo.example.com.", type = "A",
                        records = [new() { content = "131.164.170.62" }] // OUR apex A
                    }
                ]
            });
        // Registered locally so the control gate passes without live DNS; the point under
        // test is that the zone-content branch is not even consulted for owners, and that
        // an existing zone with our records proceeds to populate
        _registry.Setup(r => r.GetAsync("frodo.example.com")).ReturnsAsync(new IdentityRegistration());

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());
        var result = await registration.CreateOwnDomainZone(D("frodo.example.com"));

        Assert.That(result, Is.EqualTo(CreateOwnDomainZoneResult.Created));
        _dnsRestClient.Verify(c => c.CreateZone(
            It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<string>()), Times.Never);
        _dnsRestClient.Verify(c => c.CreateARecords(
            "frodo.example.com.", "", It.IsAny<IEnumerable<string>>()), Times.Once);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldRefuseZoneCreationInsideAHostedZone()
    {
        // demo.id.pub must never become its own zone while we host id.pub: the child
        // zone would shadow that part of the parent. Registration state is irrelevant.
        _dnsRestClient.Invocations.Clear();
        _dnsRestClient.Setup(c => c.ZoneExists("id.pub.")).ReturnsAsync(true);
        _registry.Setup(r => r.GetAsync("demo.id.pub")).ReturnsAsync(new IdentityRegistration());

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());
        var result = await registration.CreateOwnDomainZone(D("demo.id.pub"));

        Assert.That(result, Is.EqualTo(CreateOwnDomainZoneResult.ShadowsHostedZone));
        _dnsRestClient.Verify(c => c.CreateZone(
            It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<string>()), Times.Never);
        _dnsRestClient.Verify(c => c.CreateARecords(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>>()), Times.Never);
        _dnsRestClient.Invocations.Clear();
    }

    [Test, Explicit] // performs live DNS lookups (delegation + record checks)
    public async Task ItShouldRefuseZoneCreationWhenDomainControlIsNotProven()
    {
        _dnsRestClient.Invocations.Clear();
        _registry.Setup(r => r.GetAsync("frodo.example.com")).ReturnsAsync((IdentityRegistration?)null!);

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());
        var result = await registration.CreateOwnDomainZone(D("frodo.example.com"));

        Assert.That(result, Is.EqualTo(CreateOwnDomainZoneResult.ControlNotProven),
            "no registration, no delegation to our nameservers, no valid records -> refused");
        _dnsRestClient.Verify(c => c.CreateZone(
            It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<string>()), Times.Never);
        _dnsRestClient.Invocations.Clear();
    }

    // --- On-activation records (per-tenant values, e.g. DKIM TXT - docs/email-dns-plan.md) ---

    private static List<DnsConfig> TwoOnActivationTxtRecords(string domainName) =>
    [
        new()
        {
            Type = "TXT", Name = "s1._domainkey", Domain = $"s1._domainkey.{domainName}",
            Value = "v=DKIM1; k=ed25519; p=AAAA", AltValue = "v=DKIM1; k=ed25519; p=AAAA",
            Description = "DKIM key (ed25519)", Optional = true,
        },
        new()
        {
            Type = "TXT", Name = "s2._domainkey", Domain = $"s2._domainkey.{domainName}",
            Value = "v=DKIM1; k=rsa; p=BBBB", AltValue = "v=DKIM1; k=rsa; p=BBBB",
            Description = "DKIM key (rsa)", Optional = true,
        },
    ];

    [Test]
    public async Task ItShouldWriteOnActivationRecordsAsPrefixedEntriesForManagedDomains()
    {
        _dnsRestClient.Invocations.Clear();

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());
        var written = await registration.WriteOnActivationRecords(
            D("frodo.baggins.demo.rocks"), TwoOnActivationTxtRecords("frodo.baggins.demo.rocks"));

        Assert.That(written, Is.True);
        _dnsRestClient.Verify(c => c.CreateTxtRecords(
            "demo.rocks.", "s1._domainkey.frodo.baggins",
            It.Is<IEnumerable<string>>(v => v.Single() == "v=DKIM1; k=ed25519; p=AAAA")), Times.Once);
        _dnsRestClient.Verify(c => c.CreateTxtRecords(
            "demo.rocks.", "s2._domainkey.frodo.baggins",
            It.Is<IEnumerable<string>>(v => v.Single() == "v=DKIM1; k=rsa; p=BBBB")), Times.Once);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldWriteOnActivationRecordsIntoTheOwnDomainZone()
    {
        _dnsRestClient.Invocations.Clear();
        _dnsRestClient.Setup(c => c.ZoneExists("frodo.example.com.")).ReturnsAsync(true);

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());
        var written = await registration.WriteOnActivationRecords(
            D("frodo.example.com"), TwoOnActivationTxtRecords("frodo.example.com"));

        Assert.That(written, Is.True);
        _dnsRestClient.Verify(c => c.CreateTxtRecords(
            "frodo.example.com.", "s1._domainkey", It.IsAny<IEnumerable<string>>()), Times.Once);
        _dnsRestClient.Verify(c => c.CreateTxtRecords(
            "frodo.example.com.", "s2._domainkey", It.IsAny<IEnumerable<string>>()), Times.Once);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldReportManualDnsTenantsAsNotWritable()
    {
        _dnsRestClient.Invocations.Clear();
        // Not under a managed apex, and no hosted zone for the domain
        _dnsRestClient.Setup(c => c.ZoneExists("frodo.example.com.")).ReturnsAsync(false);

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());
        var written = await registration.WriteOnActivationRecords(
            D("frodo.example.com"), TwoOnActivationTxtRecords("frodo.example.com"));

        Assert.That(written, Is.False);
        _dnsRestClient.Verify(c => c.CreateTxtRecords(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>>()), Times.Never);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldReportManagedDomainsAsNotWritableWithoutPowerDnsAccess()
    {
        // An identity host without PowerDNS access cannot write the shared apex zone;
        // the caller must fall back to showing the records as instructions
        _dnsRestClient.Invocations.Clear();

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting(configured: false));
        var written = await registration.WriteOnActivationRecords(
            D("frodo.baggins.demo.rocks"), TwoOnActivationTxtRecords("frodo.baggins.demo.rocks"));

        Assert.That(written, Is.False);
        _dnsRestClient.VerifyNoOtherCalls();
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldDeleteOnActivationRecordsForManagedDomains()
    {
        _dnsRestClient.Invocations.Clear();

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());
        var deleted = await registration.DeleteOnActivationRecords(
            D("frodo.baggins.demo.rocks"), TwoOnActivationTxtRecords("frodo.baggins.demo.rocks"));

        Assert.That(deleted, Is.True);
        _dnsRestClient.Verify(c => c.DeleteTxtRecords("demo.rocks.", "s1._domainkey.frodo.baggins"), Times.Once);
        _dnsRestClient.Verify(c => c.DeleteTxtRecords("demo.rocks.", "s2._domainkey.frodo.baggins"), Times.Once);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldDeleteAnExistingOwnDomainZoneAndNeverThrow()
    {
        _dnsRestClient.Invocations.Clear();
        _dnsRestClient.Setup(c => c.ZoneExists("frodo.example.com.")).ReturnsAsync(true);

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());
        await registration.DeleteOwnDomainZone(D("frodo.example.com"));
        _dnsRestClient.Verify(c => c.DeleteZone("frodo.example.com."), Times.Once);

        // Managed domain -> no zone deletion
        await registration.DeleteOwnDomainZone(D("frodo.baggins.demo.rocks"));
        _dnsRestClient.Verify(c => c.DeleteZone("frodo.baggins.demo.rocks."), Times.Never);

        // DNS API blowing up must not propagate
        _dnsRestClient.Setup(c => c.ZoneExists("sam.example.com.")).ThrowsAsync(new System.Exception("boom"));
        Assert.DoesNotThrowAsync(() => registration.DeleteOwnDomainZone(D("sam.example.com")));
        _dnsRestClient.Invocations.Clear();
    }

    //
    // DNSSEC status (docs/byod-dnssec-plan.md)
    //

    private static DsRecordData Ds(int keyTag, string digest = "aabbcc")
    {
        return new DsRecordData(keyTag, 13, 2, digest);
    }

    [Test]
    public async Task ItShouldReportDnssecNotConfiguredWithoutZoneHosting()
    {
        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting(configured: false));

        var result = await registration.GetDnssecStatusAsync(D("frodo.example.com"));

        Assert.That(result.Status, Is.EqualTo(DnssecStatus.NotConfigured));
        _dnsRestClient.VerifyNoOtherCalls();
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldReportDnssecZoneNotHostedForMissingZonesAndManagedDomains()
    {
        _dnsRestClient.Invocations.Clear();
        _dnsRestClient.Setup(c => c.ZoneExists("frodo.example.com.")).ReturnsAsync(false);

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());

        var noZone = await registration.GetDnssecStatusAsync(D("frodo.example.com"));
        Assert.That(noZone.Status, Is.EqualTo(DnssecStatus.ZoneNotHosted));

        // Managed domains never have their own zone; PowerDNS is not even consulted
        var managed = await registration.GetDnssecStatusAsync(D("frodo.baggins.demo.rocks"));
        Assert.That(managed.Status, Is.EqualTo(DnssecStatus.ZoneNotHosted));
        _dnsRestClient.Verify(c => c.ZoneExists("frodo.baggins.demo.rocks."), Times.Never);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldComposeTheDnssecVerdictFromZoneAndParentState()
    {
        // Zone hosted and signed (PowerDNS side), parent signed, no DS yet (generic
        // DNS side, mocked at the IDnsLookupService seam) -> DsMissing with the DS
        // values the user must publish
        _dnsRestClient.Invocations.Clear();
        _dnsRestClient.Setup(c => c.ZoneExists("frodo.example.com.")).ReturnsAsync(true);
        _dnsRestClient.Setup(c => c.GetZoneDsRecords("frodo.example.com.")).ReturnsAsync([Ds(46082)]);

        var dnsLookupService = new Mock<IDnsLookupService>();
        dnsLookupService
            .Setup(x => x.IsParentZoneSignedAsync(D("frodo.example.com"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        dnsLookupService
            .Setup(x => x.GetParentDsRecordsAsync(D("frodo.example.com"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var registration = new IdentityRegistrationService(
            _loggerMock.Object,
            _registry.Object,
            ConfigurationWithZoneHosting(),
            _dnsRestClient.Object,
            _httpClientFactory.Object,
            dnsLookupService.Object,
            _jobManager.Object,
            InvitationCodeClient(ConfigurationWithZoneHosting()),
            SignupGuard(ConfigurationWithZoneHosting()),
            new NodeLock());

        var result = await registration.GetDnssecStatusAsync(D("frodo.example.com"));

        Assert.That(result.Status, Is.EqualTo(DnssecStatus.DsMissing));
        Assert.That(result.ParentZoneSigned, Is.True);
        Assert.That(result.OurDsRecords.Single().KeyTag, Is.EqualTo(46082));
        Assert.That(result.ParentDsRecords, Is.Empty);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task ItShouldPublishCdsMetadataWhenEnsuringAZone()
    {
        // CDS/CDNSKEY publication rides every successful zone ensure (idempotent),
        // so the CLI backfill upgrades existing zones too
        _dnsRestClient.Invocations.Clear();
        _dnsRestClient.Setup(c => c.ZoneExists("frodo.example.com.")).ReturnsAsync(false);
        _registry.Setup(r => r.GetAsync("frodo.example.com")).ReturnsAsync(new IdentityRegistration());

        var registration = CreateIdentityRegistrationService(ConfigurationWithZoneHosting());
        var result = await registration.CreateOwnDomainZone(D("frodo.example.com"));

        Assert.That(result, Is.EqualTo(CreateOwnDomainZoneResult.Created));
        _dnsRestClient.Verify(c => c.PublishCdsRecords("frodo.example.com."), Times.Once);
        _dnsRestClient.Invocations.Clear();
    }

    //
    // Single-identity repoint (moving an identity between hosts)
    //

    private static OdinConfiguration ConfigurationWithTenantMail()
    {
        return new OdinConfiguration
        {
            Registry = ConfigurationWithZoneHosting().Registry,
            Email = new OdinConfiguration.EmailSection
            {
                TenantMail = new OdinConfiguration.TenantMailSection
                {
                    Enabled = true,
                    MxNodes = ["mx1.target.example"],
                    SpfIncludeTarget = "spf.example",
                    DmarcReportEmail = "dmarc@example.com",
                    TlsReportEmail = "tls@example.com",
                }
            }
        };
    }

    // What this host would write for frodo.baggins.demo.rocks, read off a dry run against a zone without it
    private async Task<List<DnsRrset>> DesiredRrsetsAsync(IdentityRegistrationService registration)
    {
        _dnsRestClient.Setup(c => c.GetZone("demo.rocks.")).ReturnsAsync(new ZoneWithRecordsBuilder().Build());
        var plan = await registration.RepointIdentityDnsAsync(D("frodo.baggins.demo.rocks"), 3600, commit: false);
        Assert.That(plan.All(c => c.Current == null && c.Changes), Is.True);
        return plan.Select(c => c.Desired).ToList();
    }

    [Test]
    public async Task RepointWritesOnlyTheIdentitysRrsetsThatDiffer_TheMailSetIncluded()
    {
        _dnsRestClient.Invocations.Clear();
        var registration = CreateIdentityRegistrationService(ConfigurationWithTenantMail());
        var desired = await DesiredRrsetsAsync(registration);

        Assert.That(desired.Select(r => $"{r.Type} {r.Name}"), Is.EquivalentTo(new[]
        {
            "A frodo.baggins.demo.rocks.",
            "CNAME capi.frodo.baggins.demo.rocks.",
            "CNAME file.frodo.baggins.demo.rocks.",
            "MX frodo.baggins.demo.rocks.",
            "TXT frodo.baggins.demo.rocks.",
            "TXT _dmarc.frodo.baggins.demo.rocks.",
            "TXT _mta-sts.frodo.baggins.demo.rocks.",
            "TXT _smtp._tls.frodo.baggins.demo.rocks.",
            "CNAME mta-sts.frodo.baggins.demo.rocks.",
        }));

        // As the source left them: its address, alias host, MX and policy id; SPF, DMARC and TLS-RPT alike
        bool Moves(DnsRrset r) => r.Type is "A" or "CNAME" or "MX" || r.Name.StartsWith("_mta-sts.");
        var zone = ZoneBuilderOf(desired, rrset => Moves(rrset) ? ["source-" + rrset.Contents[0]] : null);
        zone.Add("hb1._domainkey.frodo.baggins.demo.rocks.", "TXT", 3600, "\"v=DKIM1; p=abc\"");
        zone.Add("sam.gamgee.demo.rocks.", "A", 3600, "10.0.0.9");
        _dnsRestClient.Setup(c => c.GetZone("demo.rocks.")).ReturnsAsync(zone.Build());

        List<DnsRrset>? written = null;
        _dnsRestClient.Setup(c => c.ReplaceRrsets("demo.rocks.", It.IsAny<IReadOnlyCollection<DnsRrset>>()))
            .Callback<string, IReadOnlyCollection<DnsRrset>>((_, rrsets) => written = rrsets.ToList())
            .Returns(Task.CompletedTask);

        var plan = await registration.RepointIdentityDnsAsync(D("frodo.baggins.demo.rocks"), 3600, commit: true);

        var expectedChanges = desired.Where(Moves).Select(r => $"{r.Type} {r.Name}").ToList();
        Assert.That(expectedChanges, Has.Count.EqualTo(6), string.Join(", ", expectedChanges));
        Assert.That(plan.Where(c => c.Changes).Select(c => $"{c.Desired.Type} {c.Desired.Name}"), Is.EquivalentTo(expectedChanges));
        Assert.That(written?.Select(r => $"{r.Type} {r.Name}"), Is.EquivalentTo(expectedChanges),
            "one write, of the changed rrsets only: never DKIM, never another tenant");
        _dnsRestClient.Verify(c => c.ReplaceRrsets(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<DnsRrset>>()), Times.Once);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task RepointWithANewTtlChangesOnlyTheTtl_AndADryRunWritesNothing()
    {
        _dnsRestClient.Invocations.Clear();
        var registration = CreateIdentityRegistrationService(ConfigurationWithTenantMail());
        var desired = await DesiredRrsetsAsync(registration);
        _dnsRestClient.Setup(c => c.GetZone("demo.rocks.")).ReturnsAsync(ZoneOf(desired));

        var unchanged = await registration.RepointIdentityDnsAsync(D("frodo.baggins.demo.rocks"), 3600, commit: false);
        Assert.That(unchanged.Where(c => c.Changes), Is.Empty, "this host's values at the same TTL");

        var lowered = await registration.RepointIdentityDnsAsync(D("frodo.baggins.demo.rocks"), 60, commit: false);
        Assert.That(lowered.All(c => c.Changes && c.Current!.Contents.SequenceEqual(c.Desired.Contents) && c.Desired.Ttl == 60), Is.True);

        _dnsRestClient.Verify(c => c.ReplaceRrsets(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<DnsRrset>>()), Times.Never);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public void RepointRefusesAnOwnDomainWhoseZoneIsNotOurs()
    {
        _dnsRestClient.Invocations.Clear();
        _dnsRestClient.Setup(c => c.ZoneExists("frodo.example.com.")).ReturnsAsync(false);
        var registration = CreateIdentityRegistrationService(ConfigurationWithTenantMail());

        var e = Assert.ThrowsAsync<OdinSystemException>(() => registration.RepointIdentityDnsAsync(D("frodo.example.com"), 3600, commit: true));
        Assert.That(e!.Message, Does.Contain("no zone in our DNS"));
        _dnsRestClient.Verify(c => c.ReplaceRrsets(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<DnsRrset>>()), Times.Never);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task DeletingAnIdentitysDnsDeletesItOnlyWhenItPointsHere()
    {
        _dnsRestClient.Invocations.Clear();
        var registration = CreateIdentityRegistrationService(ConfigurationWithTenantMail());
        var desired = await DesiredRrsetsAsync(registration);
        _dnsRestClient.Setup(c => c.GetZone("demo.rocks.")).ReturnsAsync(ZoneOf(desired));

        var dryRun = await registration.DeleteIdentityDnsAsync(D("frodo.baggins.demo.rocks"), commit: false);
        Assert.That(dryRun, Has.Count.EqualTo(desired.Count), "lists what it would delete");
        _dnsRestClient.Verify(c => c.DeleteARecords(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        await registration.DeleteIdentityDnsAsync(D("frodo.baggins.demo.rocks"), commit: true);
        _dnsRestClient.Verify(c => c.DeleteARecords("demo.rocks.", "frodo.baggins"), Times.Once);
        _dnsRestClient.Verify(c => c.DeleteTxtRecords("demo.rocks.", $"{DkimKeyGenerator.Ed25519Selector}._domainkey.frodo.baggins"), Times.Once,
            "its DKIM TXTs go too");
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task DeletingAnIdentitysDnsIsRefusedWhenItPointsElsewhere()
    {
        // The source after a move: the records are the target's
        _dnsRestClient.Invocations.Clear();
        var registration = CreateIdentityRegistrationService(ConfigurationWithTenantMail());
        var desired = await DesiredRrsetsAsync(registration);
        _dnsRestClient.Setup(c => c.GetZone("demo.rocks.")).ReturnsAsync(ZoneOf(desired, rrset => rrset.Type == "A" ? ["10.9.9.9"] : null));

        var e = Assert.ThrowsAsync<OdinSystemException>(() => registration.DeleteIdentityDnsAsync(D("frodo.baggins.demo.rocks"), commit: true));
        Assert.That(e!.Message, Does.Contain("points at 10.9.9.9, not at this host"));
        _dnsRestClient.Verify(c => c.DeleteARecords(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _dnsRestClient.Verify(c => c.DeleteTxtRecords(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _dnsRestClient.Invocations.Clear();
    }

    [Test]
    public async Task DeletingAnOwnDomainsDnsDeletesItsZone_AndAFailureIsTheCallersToSee()
    {
        _dnsRestClient.Invocations.Clear();
        _dnsRestClient.Setup(c => c.ZoneExists("frodo.example.com.")).ReturnsAsync(true);
        _dnsRestClient.Setup(c => c.GetZone("frodo.example.com.")).ReturnsAsync(new ZoneWithRecords
        {
            name = "frodo.example.com.",
            rrsets = [new ZoneWithRecords.Rrset { name = "frodo.example.com.", type = "A", ttl = 3600,
                records = [new ZoneWithRecords.Record { content = "131.164.170.62" }] }]
        });
        var registration = CreateIdentityRegistrationService(ConfigurationWithTenantMail());

        await registration.DeleteIdentityDnsAsync(D("frodo.example.com"), commit: true);
        _dnsRestClient.Verify(c => c.DeleteZone("frodo.example.com."), Times.Once);

        // Unlike a tenant's deletion used to, a deliberate DNS delete does not swallow a PowerDNS failure
        _dnsRestClient.Setup(c => c.DeleteZone("frodo.example.com.")).ThrowsAsync(new System.Exception("boom"));
        Assert.ThrowsAsync<System.Exception>(() => registration.DeleteIdentityDnsAsync(D("frodo.example.com"), commit: true));
        _dnsRestClient.Invocations.Clear();
    }

    // A zone holding the given rrsets, each as it is or with the contents <paramref name="contentsOf"/> gives it
    private static ZoneWithRecordsBuilder ZoneBuilderOf(IEnumerable<DnsRrset> rrsets, Func<DnsRrset, string[]?>? contentsOf = null)
    {
        var zone = new ZoneWithRecordsBuilder();
        foreach (var rrset in rrsets)
        {
            zone.Add(rrset.Name, rrset.Type, 3600, contentsOf?.Invoke(rrset) ?? rrset.Contents.ToArray());
        }
        return zone;
    }

    private static ZoneWithRecords ZoneOf(IEnumerable<DnsRrset> rrsets, Func<DnsRrset, string[]?>? contentsOf = null) =>
        ZoneBuilderOf(rrsets, contentsOf).Build();

    private sealed class ZoneWithRecordsBuilder
    {
        private readonly List<ZoneWithRecords.Rrset> _rrsets = [];

        public ZoneWithRecordsBuilder Add(string name, string type, int ttl, params string[] contents)
        {
            _rrsets.Add(new ZoneWithRecords.Rrset
            {
                name = name, type = type, ttl = ttl,
                records = contents.Select(c => new ZoneWithRecords.Record { content = c }).ToList()
            });
            return this;
        }

        public ZoneWithRecords Build() => new() { name = "demo.rocks.", rrsets = _rrsets };
    }
}
