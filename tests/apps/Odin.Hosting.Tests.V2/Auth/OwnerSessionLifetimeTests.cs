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
using Microsoft.Net.Http.Headers;
using Odin.Services.Base;

namespace Odin.Hosting.Tests.V2.Auth;

/// <summary>
/// An owner session lives six months from its last use, not from its login: a device in use stays logged in.  Its row
/// in the client registrations table decides, so these tests set that row (or the date login wrote) and forget the
/// cached contexts, as standing months later without a clock to fake.
/// </summary>
[TestFixture]
public class OwnerSessionLifetimeTests : V2Fixture
{
    [Test]
    public async Task ASessionInUseOutlivesSixMonthsFromItsLogin()
    {
        var owner = await LoginAsOwner();

        // Logged in more than six months ago, used since: login's date has passed, the row's has not
        await SetRowAsync(owner, row =>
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

        await SetRowAsync(owner, row => row.expiresAt = UnixTimeUtc.Now().AddDays(-1));

        var valid = await AuthClient().IsValid(owner.Token.Id);
        Assert.That(valid.StatusCode, Is.EqualTo(HttpStatusCode.OK), valid.Error?.Content);
        Assert.That(valid.Content, Is.False, "the row expired");
    }

    [TestCase(SignInHttp.V1OwnerAuth)]
    [TestCase(SignInHttp.V2OwnerAuth)]
    public async Task VerifyingTheSessionSendsTheCookieAgainForAnotherSixMonths(string ownerAuth)
    {
        var owner = await LoginAsOwner();
        var request = SignInHttp.Request(HttpMethod.Get, PrimaryIdentity, $"{ownerAuth}/verifyToken",
            (SignInHttp.OwnerCookie, owner.Token.ToString()));

        using var client = Host.CreateClient();
        var response = await client.SendAsync(request);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var cookie = SetCookieHeaderValue.ParseList(response.Headers.GetValues("Set-Cookie").ToList())
            .SingleOrDefault(c => c.Name == SignInHttp.OwnerCookie);
        Assert.That(cookie?.Expires, Is.Not.Null, string.Join(" | ", response.Headers.GetValues("Set-Cookie")));
        Assert.That(Uri.UnescapeDataString(cookie!.Value.ToString()), Is.EqualTo(owner.Token.ToString()), "the same session");
        Assert.That(cookie.Expires!.Value.UtcDateTime, Is.EqualTo(DateTime.UtcNow.AddMonths(6)).Within(TimeSpan.FromMinutes(5)));
    }

    private async Task SetRowAsync(OwnerSession owner, System.Action<ClientRegistrationsRecord> change)
    {
        var tenant = Host.GetTenantScope(owner.Identity.DomainName);
        await using (var scope = tenant.BeginLifetimeScope())
        {
            var table = scope.Resolve<TableClientRegistrations>();
            var row = await table.GetAsync(owner.Token.Id);
            Assert.That(row, Is.Not.Null, "precondition: the session has a row");
            change(row!);
            await table.UpsertAsync(row!);
        }

        await tenant.Resolve<OdinContextCache>().ResetAsync();
    }

    private IOwnerAuthenticationClient AuthClient() =>
        Host.AnonymousRefitFor<IOwnerAuthenticationClient>(PrimaryIdentity);
}
