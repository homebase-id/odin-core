#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Cryptography.Data;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Time;
using Odin.Hosting.Tests.OwnerApi.Authentication;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.YouAuth;
using Odin.Services.Authorization.ExchangeGrants;
using Microsoft.Net.Http.Headers;

namespace Odin.Hosting.Tests.V2.Auth;

/// <summary>
/// An owner session lives six months from its last use, not from its login: a device in use stays logged in.  Its row
/// in the client registrations table decides, so these tests set that row, or the date login wrote.
/// </summary>
[TestFixture]
public class OwnerSessionLifetimeTests : V2Fixture
{
    [Test]
    public async Task ASessionInUseOutlivesSixMonthsFromItsLogin()
    {
        var owner = await LoginAsOwner();

        // Logged in more than six months ago, used since: login's date has passed, the row's has not
        await ChangeClientRegistrationRowAsync(owner, owner.Token.Id, row =>
        {
            var registration = OdinSystemSerializer.Deserialize<OwnerConsoleClientRegistration>(row.value)!;
            registration.ExpiryUnixTime = UnixTimeUtc.Now().AddDays(-1).seconds;
            row.value = registration.GetValue();
        });

        var valid = await AuthClient().IsValid(owner.Token.Id);
        Assert.That(valid.StatusCode, Is.EqualTo(HttpStatusCode.OK), valid.Error?.Content);
        Assert.That(valid.Content, Is.True, "a session in use is not ended by its login date");
    }

    [Test]
    public async Task ASessionUnusedForSixMonthsIsGone()
    {
        var owner = await LoginAsOwner();

        await ChangeClientRegistrationRowAsync(owner, owner.Token.Id, row => row.expiresAt = UnixTimeUtc.Now().AddDays(-1));

        var valid = await AuthClient().IsValid(owner.Token.Id);
        Assert.That(valid.StatusCode, Is.EqualTo(HttpStatusCode.OK), valid.Error?.Content);
        Assert.That(valid.Content, Is.False, "the row expired");
    }

    [TestCase(SignInHttp.V1OwnerAuth)]
    [TestCase(SignInHttp.V2OwnerAuth)]
    public async Task VerifyingTheSessionMovesItsExpiryAndSendsTheCookieAgain(string ownerAuth)
    {
        var owner = await LoginAsOwner();
        // Used last some three months ago: past the once-a-day throttle
        await ChangeClientRegistrationRowAsync(owner, owner.Token.Id, row => row.expiresAt = UnixTimeUtc.Now().AddDays(80));

        var response = await VerifyAsync(ownerAuth, owner.Token.ToString());

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var row = await ReadRowAsync(owner);
        Assert.That(row.expiresAt.milliseconds,
            Is.EqualTo(UnixTimeUtc.Now().AddSeconds(row.ttl).milliseconds).Within((long)TimeSpan.FromMinutes(5).TotalMilliseconds),
            "six months on from now");

        var line = SignInHttp.SetCookieLine(response, SignInHttp.OwnerCookie);
        Assert.That(line, Is.Not.Null, $"no owner cookie; Set-Cookie: {string.Join(" | ", SetCookies(response))}");
        var cookie = SetCookieHeaderValue.Parse(line);
        Assert.That(Uri.UnescapeDataString(cookie.Value.ToString()), Is.EqualTo(owner.Token.ToString()), "the same session");
        Assert.That(cookie.Expires?.UtcDateTime, Is.EqualTo(DateTime.UtcNow.AddMonths(6)).Within(TimeSpan.FromMinutes(5)), line);
    }

    [TestCase(SignInHttp.V1OwnerAuth)]
    [TestCase(SignInHttp.V2OwnerAuth)]
    public async Task ALoggedOutSessionsVerifySendsNoCookie(string ownerAuth)
    {
        var owner = await LoginAsOwner();
        var expire = await AuthClient().Expire(owner.Token.Id);
        Assert.That(expire.StatusCode, Is.EqualTo(HttpStatusCode.OK), expire.Error?.Content);

        var response = await VerifyAsync(ownerAuth, owner.Token.ToString());

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("false"));
        Assert.That(SignInHttp.SetCookieLine(response, SignInHttp.OwnerCookie), Is.Null, string.Join(" | ", SetCookies(response)));
    }

    [TestCase(SignInHttp.V1OwnerAuth)]
    [TestCase(SignInHttp.V2OwnerAuth)]
    public async Task AnAppsTokenIsNotAnOwnerSession(string ownerAuth)
    {
        // An app's registration has no login date: that alone used to refuse it, so the row's type must
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        await owner.Admin.EnsureAppRegistered(appId);
        var (appToken, _) = await owner.Admin.RegisterAppClient(appId);
        var asOwner = new ClientAuthenticationToken
        {
            Id = appToken.Id,
            AccessTokenHalfKey = appToken.AccessTokenHalfKey,
            ClientTokenType = ClientTokenType.Owner
        };

        var response = await VerifyAsync(ownerAuth, asOwner.ToString());

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("false"));
        Assert.That(SignInHttp.SetCookieLine(response, SignInHttp.OwnerCookie), Is.Null, string.Join(" | ", SetCookies(response)));
    }

    private async Task<HttpResponseMessage> VerifyAsync(string ownerAuth, string ownerCookie)
    {
        var request = SignInHttp.Request(HttpMethod.Get, PrimaryIdentity, $"{ownerAuth}/verifyToken",
            (SignInHttp.OwnerCookie, ownerCookie));
        using var client = Host.CreateClient();
        return await client.SendAsync(request);
    }

    private static string[] SetCookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var lines) ? lines.ToArray() : [];

    private async Task<ClientRegistrationsRecord> ReadRowAsync(OwnerSession owner)
    {
        await using var scope = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope();
        var row = await scope.Resolve<TableClientRegistrations>().GetAsync(owner.Token.Id);
        Assert.That(row, Is.Not.Null, "the session has a row");
        return row!;
    }

    private IOwnerAuthenticationClient AuthClient() =>
        Host.AnonymousRefitFor<IOwnerAuthenticationClient>(PrimaryIdentity);
}
