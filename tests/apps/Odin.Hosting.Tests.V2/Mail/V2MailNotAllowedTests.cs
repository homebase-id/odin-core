#nullable enable
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Odin.Core.Cryptography.Pgp;
using Odin.Hosting.Controllers.OwnerToken.Mail;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Mail;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Drives;
using Odin.Services.Registry;

namespace Odin.Hosting.Tests.V2.Mail;

/// <summary>
/// A host that runs email, for an identity that may not have it: nothing sets email up, and a mailbox
/// that already exists is kept.
/// </summary>
public class V2MailNotAllowedTests : V2Fixture
{
    private const string Address = "mail@frodo.dotyou.cloud";

    // The mailboxes that get made are Sam's: DKIM keys and plans live in the system database, which the reset between tests leaves
    private const string KeptAddress = "mail@sam.dotyou.cloud";

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    protected override IReadOnlyDictionary<string, string?> ConfigOverrides =>
        new Dictionary<string, string?>
        {
            ["Email:TenantMail:Enabled"] = "true",
            ["Email:TenantMail:MxNodes:0"] = "mx1.dotyou.cloud",
            ["Email:TenantMail:SpfIncludeTarget"] = "spf.dotyou.cloud",
            ["Email:TenantMail:DmarcReportEmail"] = "dmarc@dotyou.cloud",
            ["Email:TenantMail:TlsReportEmail"] = "tlsrpt@dotyou.cloud",
            ["Email:DkimStorageKey"] = "BAADF00DBAADF00DBAADF00DBAADF00DBAADF00DBAADF00DBAADF00DBAADF00D",
        };

    private async Task<V2MailClient> EmailAppAsync(string? identity = null)
    {
        var caller = await SetupCaller(CallerSpec.App(
            new DriveSpec(EmailApp.EmailDrive, "Email", AllowAnonymousReads: false, OwnerOnly: true),
            DrivePermission.ReadWrite), identity);
        return new V2MailClient(caller.Identity, caller.Factory);
    }

    private Task SetEmailAsync(bool enabled) =>
        Host.Server.Services.GetRequiredService<IIdentityRegistry>()
            .SetPlanAsync(Identities.Sam, "test", null, null, enabled, null);

    [Test]
    public async Task TheAppCannotSetEmailUp()
    {
        var mail = await EmailAppAsync();

        var setup = await mail.EnsureMailboxAsync(Address);
        Assert.That(setup.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(setup.Error!.Content, Does.Contain("include email"));

        // A published key counts as having email, so it must not be a way around
        var key = await mail.GenerateKeyAsync(Address);
        Assert.That(key.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var password = await mail.IssueAppPasswordAsync(Address, "Thunderbird");
        Assert.That(password.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var status = (await mail.GetStatusAsync()).Content!;
        Assert.That(status.EmailAllowed, Is.False);
        Assert.That(status.MailboxProvisioned, Is.False);
        Assert.That(status.Activated, Is.False);
        Assert.That(status.DkimRecords, Is.Empty, "refused before anything was made");
    }

    [Test]
    public async Task TheOwnerConsoleCannotSetEmailUp()
    {
        var client = (await LoginAsOwner()).RefitFor<IMailTestHttpClientForOwner>();

        var activation = await client.Activate(new ActivateMailRequest
        {
            PublicCertificateArmored = OpenPgpKeyManagement.GenerateP384KeyMaterial(Address).PublicCertificateArmored,
            PrimaryEmailAddress = Address,
        });
        Assert.That(activation.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var records = await client.PublishDnsRecords();
        Assert.That(records.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var status = (await client.GetStatus()).Content!;
        Assert.That(status.Activated, Is.False);
        Assert.That(status.DkimRecords, Is.Empty, "refused before anything was made");
    }

    [Test]
    public async Task AMailboxSetUpWhileAllowedIsKeptWhenEmailIsTakenAway()
    {
        var mail = await EmailAppAsync(Identities.Sam);
        await SetEmailAsync(true);
        Assert.That((await mail.EnsureMailboxAsync(KeptAddress)).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await SetEmailAsync(false);

        Assert.That((await mail.GetStatusAsync()).Content!.EmailAllowed, Is.False);
        Assert.That((await mail.EnsureMailboxAsync(KeptAddress)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await mail.GenerateKeyAsync(KeptAddress)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await mail.IssueAppPasswordAsync(KeptAddress, "Thunderbird")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task AMailboxFromTheOwnerConsoleIsKeptToo()
    {
        var client = (await LoginAsOwner(Identities.Sam)).RefitFor<IMailTestHttpClientForOwner>();
        var request = new ActivateMailRequest
        {
            PublicCertificateArmored = OpenPgpKeyManagement.GenerateP384KeyMaterial(KeptAddress).PublicCertificateArmored,
            PrimaryEmailAddress = KeptAddress,
        };
        await SetEmailAsync(true);
        Assert.That((await client.Activate(request)).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await SetEmailAsync(false);

        Assert.That((await client.Activate(request)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await client.PublishDnsRecords()).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }
}
