using System.Collections.Generic;

#nullable enable

namespace Odin.Hosting.Tests.V2.Mail;

internal static class MailTestConfig
{
    /// <summary>A host that runs tenant mail, with the config its DNS records are made from and no mail server.</summary>
    public static readonly IReadOnlyDictionary<string, string?> TenantMailWithoutRelay =
        new Dictionary<string, string?>
        {
            ["HostingProvider:DefaultEmailEnabled"] = "true",
            ["Email:TenantMail:Enabled"] = "true",
            ["Email:TenantMail:MxNodes:0"] = "mx1.dotyou.cloud",
            ["Email:TenantMail:SpfIncludeTarget"] = "_spf.dotyou.cloud",
            ["Email:TenantMail:DmarcReportEmail"] = "dmarc-reports@dotyou.cloud",
            ["Email:TenantMail:TlsReportEmail"] = "tls-reports@dotyou.cloud",
            ["Email:DkimStorageKey"] = "BAADF00DBAADF00DBAADF00DBAADF00DBAADF00DBAADF00DBAADF00DBAADF00D",
        };
}
