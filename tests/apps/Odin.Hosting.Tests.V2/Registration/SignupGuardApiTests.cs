#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Odin.Core.Http;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Hosting;
using Odin.Services.Configuration;
using Odin.Services.Registry.Registration;

namespace Odin.Hosting.Tests.V2.Registration;

/// <summary>
/// The sign-up page's calls on the provisioning domain, with the sign-up guard's service faked: what each answers, and that
/// nothing is made without a pass. The client's own handling is in IdentityRegistrationServiceTest.
/// </summary>
public class SignupGuardApiTests : V2Fixture
{
    private const string ProvisioningDomain = "provisioning.dotyou.cloud";
    private const string Code = "configured";
    private const string GoodPass = "good-pass";

    private readonly FakeGuard _guard = new();

    protected override bool ResetBetweenTests => false;

    protected override IReadOnlyDictionary<string, string?> ConfigOverrides => new Dictionary<string, string?>
    {
        ["Registry:ProvisioningEnabled"] = "true",
        ["Registry:ProvisioningDomain"] = ProvisioningDomain,
        ["Registry:InvitationCodes:0"] = Code,
        ["Registry:InvitationCodeService:Url"] = "https://guard.example.com",
        ["Registry:InvitationCodeService:ApiKey"] = "key",
        ["Registry:PowerDnsApiKey"] = "", // makes no zones, so no test looks anything up in DNS
    };

    // The service is down in some of these, which is an error for whoever runs the host
    protected override IReadOnlyCollection<string> ToleratedErrorLogSubstrings => ["Sign-up guard", "Invitation-code \"validate\" failed"];

    protected override void ConfigureRootContainer(ContainerBuilder cb)
    {
        var httpClientFactory = new Mock<IDynamicHttpClientFactory>();
        httpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>(), It.IsAny<Action<ClientHandlerConfig>?>()))
            .Returns(() => new HttpClient(_guard, disposeHandler: false));
        cb.Register(c => new InvitationCodeServiceClient(c.Resolve<OdinConfiguration>(), httpClientFactory.Object,
            c.Resolve<ILogger<InvitationCodeServiceClient>>())).SingleInstance();
    }

    [SetUp]
    public void GuardIsUp() => (_guard.Down, _guard.Full, _guard.CodeRequired) = (false, false, true);

    [Test]
    public async Task ThePageAsksWhetherToShowItsFormThenForAPass()
    {
        var check = await JsonOf(await SendAsync(HttpMethod.Get, "check-signup"));
        Assert.That((string?)check["answer"], Is.EqualTo("pass"));
        Assert.That(check["passId"], Is.Null, "looking gives no pass");

        var pass = await JsonOf(await SendAsync(HttpMethod.Post, $"request-signup-pass/frodo.example.com?invitation-code={Code}"));
        Assert.That((string?)pass["passId"], Is.EqualTo(GoodPass));
        Assert.That((long)pass["expiresAt"]!, Is.EqualTo(1234));
    }

    [Test]
    public async Task APassNeedsAValidInvitationCode()
    {
        var response = await SendAsync(HttpMethod.Post, "request-signup-pass/frodo.example.com?invitation-code=wrong");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ACodeCanBeLeftOutOnlyWhereItIsOptional(bool required)
    {
        _guard.CodeRequired = required;
        Assert.That((bool)await JsonOf(await SendAsync(HttpMethod.Get, "is-invitation-code-needed")), Is.EqualTo(required));
        var check = await JsonOf(await SendAsync(HttpMethod.Get, "check-signup"));
        Assert.That((bool)check["invitationCodeNeeded"]!, Is.EqualTo(required));
        Assert.That((bool)check["takesInvitationCodes"]!, Is.True);

        var expected = required ? HttpStatusCode.BadRequest : HttpStatusCode.OK;
        Assert.That((await SendAsync(HttpMethod.Post, "request-signup-pass/frodo.example.com")).StatusCode, Is.EqualTo(expected));
        Assert.That((await SendAsync(HttpMethod.Post, "create-own-domain-zone/frodo.example.com", GoodPass)).StatusCode, Is.EqualTo(expected));
        Assert.That((await SendAsync(HttpMethod.Post, "request-signup-pass/frodo.example.com?invitation-code=wrong")).StatusCode,
            Is.EqualTo(HttpStatusCode.BadRequest), "one that is entered must be valid");
    }

    [Test]
    public async Task WhetherACodeIsNeededIsNotGuessedWhenTheServiceIsDown()
    {
        _guard.Down = true;
        var response = await SendAsync(HttpMethod.Get, "is-invitation-code-needed");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public async Task ATakenNameGetsNoPass()
    {
        var response = await SendAsync(HttpMethod.Post, $"request-signup-pass/{Identities.Frodo}?invitation-code={Code}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));
    }

    [TestCase("create-managed-domain/homebase.example/frodo")]
    [TestCase("create-own-domain-zone/frodo.example.com")]
    public async Task NoDnsIsMadeWithoutAGoodPass(string path)
    {
        path += $"?invitation-code={Code}";
        Assert.That((await SendAsync(HttpMethod.Post, path)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var bad = await SendAsync(HttpMethod.Post, path, "made-up");
        Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await bad.Content.ReadAsStringAsync(), Does.Contain("signupPassNotValid"));

        _guard.Down = true;
        var down = await SendAsync(HttpMethod.Post, path, GoodPass);
        Assert.That(down.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(down.Headers.RetryAfter, Is.Not.Null);
    }

    [Test]
    public async Task AGoodPassInTheHeaderIsLetThrough()
    {
        var response = await SendAsync(HttpMethod.Post, $"create-own-domain-zone/frodo.example.com?invitation-code={Code}", GoodPass);
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        Assert.That(body, Does.Contain("notConfigured"), "this host makes no zones, which it only says past the guard");
    }

    // The same service checks codes: a good one must not be called invalid because the service is down
    [Test]
    public async Task WhenTheGuardIsDownACodeIsNotBlamed()
    {
        const string serviceCode = "K7QX-M2PD-9FHW";
        _guard.Down = true;
        var asked = await SendAsync(HttpMethod.Post, $"request-signup-pass/frodo.example.com?invitation-code={serviceCode}");
        Assert.That(asked.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        var create = await SendAsync(HttpMethod.Post, $"create-own-domain-zone/frodo.example.com?invitation-code={serviceCode}", GoodPass);
        Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public async Task APassAlreadyHeldIsSentAlongWithTheCheck()
    {
        _guard.Full = true;
        Assert.That((string?)(await JsonOf(await SendAsync(HttpMethod.Get, "check-signup")))["answer"], Is.EqualTo("busy"));
        Assert.That((string?)(await JsonOf(await SendAsync(HttpMethod.Get, "check-signup", GoodPass)))["answer"], Is.EqualTo("pass"));
    }

    [Test]
    public async Task WhenTheGuardIsDownThePageIsToldSo()
    {
        _guard.Down = true;
        Assert.That((string?)(await JsonOf(await SendAsync(HttpMethod.Get, "check-signup")))["answer"], Is.EqualTo("unavailable"));
    }

    private static async Task<JsonNode> JsonOf(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        return JsonNode.Parse(body)!;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? pass = null)
    {
        using var client = Host.CreateClient();
        var request = new HttpRequestMessage(method, $"https://{ProvisioningDomain}/api/registration/v1/registration/{path}");
        if (pass != null)
        {
            request.Headers.Add("Signup-Pass", pass);
        }
        return await client.SendAsync(request);
    }

    private sealed class FakeGuard : HttpMessageHandler
    {
        public bool Down;
        public bool Full;
        public bool CodeRequired = true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down)
            {
                return new HttpResponseMessage(HttpStatusCode.BadGateway) { RequestMessage = request };
            }
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            object answer = request.RequestUri!.AbsolutePath switch
            {
                "/api/v1/signup-guard/check" => new { answer = Full && (string?)body["passId"] != GoodPass ? "busy" : "pass", codeRequired = CodeRequired },
                "/api/v1/signup-guard/request" => new { answer = "pass", passId = GoodPass, expiresAt = 1234 },
                "/api/v1/signup-guard/validate" => new { valid = (string?)body["passId"] == GoodPass },
                "/api/v1/signup-guard/invitation-code" => new { required = CodeRequired },
                _ => new { valid = false }, // an invitation code
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer), RequestMessage = request };
        }
    }
}
