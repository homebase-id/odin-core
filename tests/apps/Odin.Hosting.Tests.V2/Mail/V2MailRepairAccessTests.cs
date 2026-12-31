using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2;
using Odin.Services.Apps.Platform;
using Odin.Services.Drives;
using Odin.Services.Email;
using Refit;

#nullable enable

namespace Odin.Hosting.Tests.V2.Mail;

/// <summary>
/// Who may repair the email DNS records (<c>mail/owner/publish-dns-records</c>): the owner console, and an app with Read
/// and Write on the email drive.
/// </summary>
[TestFixture]
public class V2MailRepairAccessTests : V2Fixture
{
    public interface IRoutes
    {
        [Post(UnifiedApiRouteConstants.MailOwner + "/publish-dns-records")]
        Task<ApiResponse<MailDnsPublishResult>> PublishDnsRecords();
    }

    protected override IReadOnlyDictionary<string, string?> ConfigOverrides =>
        new Dictionary<string, string?>
        {
            ["Email:TenantMail:Enabled"] = "true",
            ["Email:TenantMail:MxNodes:0"] = "mx1.dotyou.cloud",
            ["Email:TenantMail:SpfIncludeTarget"] = "_spf.dotyou.cloud",
            ["Email:TenantMail:DmarcReportEmail"] = "dmarc-reports@dotyou.cloud",
            ["Email:TenantMail:TlsReportEmail"] = "tls-reports@dotyou.cloud",
            ["Email:DkimStorageKey"] = "BAADF00DBAADF00DBAADF00DBAADF00DBAADF00DBAADF00DBAADF00DBAADF00D",
        };

    private static DriveSpec EmailDrive() => new(EmailApp.EmailDrive, "Email", AllowAnonymousReads: false, OwnerOnly: true);

    public static IEnumerable<object[]> RepairCases()
    {
        yield return [CallerSpec.Owner(EmailDrive()), HttpStatusCode.OK];
        yield return [CallerSpec.App(EmailDrive(), DrivePermission.ReadWrite), HttpStatusCode.OK];
        yield return [CallerSpec.App(EmailDrive(), DrivePermission.Read), HttpStatusCode.Forbidden];
        yield return [CallerSpec.App(EmailDrive(), DrivePermission.Write), HttpStatusCode.Forbidden];
        yield return [CallerSpec.Guest(DriveSpec.Anon(), DrivePermission.Read), HttpStatusCode.Forbidden];
    }

    [Test, TestCaseSource(nameof(RepairCases))]
    public async Task RepairNeedsReadAndWriteOnTheEmailDrive(CallerSpec spec, HttpStatusCode expected)
    {
        var caller = await SetupCaller(spec);
        var response = await caller.RefitFor<IRoutes>().PublishDnsRecords();

        Assert.That(response.StatusCode, Is.EqualTo(expected), response.Error?.Content);
        if (expected == HttpStatusCode.OK)
        {
            Assert.That(response.Content!.Records, Is.Not.Empty);
        }
    }

    [Test]
    public async Task AnAppWithoutTheEmailDriveIsRefused_ChatToo()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await owner.Admin.EnsureDrive(EmailApp.EmailDrive, "Email", allowAnonymousReads: false, ownerOnly: true);
        var otherDrive = await SetupCaller(CallerSpec.App(DriveSpec.Secured(), DrivePermission.ReadWrite));
        await GiveTheChatDriveAnOlderIdentityHasAsync(owner);
        var chat = await AppSession.ForRegisteredAppAsync(owner, ChatApp.AppId);

        foreach (var app in new[] { otherDrive, chat })
        {
            var response = await app.RefitFor<IRoutes>().PublishDnsRecords();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        }
    }

    /// <summary>As before the route took apps: the console's button needs no email drive.</summary>
    [Test]
    public async Task TheOwnerRepairsBeforeTheEmailDriveExists()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        Assert.That((await owner.Admin.GetDrives()).Select(d => d.TargetDriveInfo), Has.None.EqualTo(EmailApp.EmailDrive));

        var response = await owner.RefitFor<IRoutes>().PublishDnsRecords();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        Assert.That(response.Content!.Records, Is.Not.Empty);
    }
}
