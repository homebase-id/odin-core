using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Odin.Hosting.Controllers.Base;
using Odin.Hosting.Controllers.OwnerToken.Security;
using Odin.Hosting.UnifiedV2.Authentication.Policy;
using Odin.Services.Authentication.Owner;
using Odin.Services.Configuration;
using Odin.Services.Dns.Health;
using Odin.Services.Security;
using Odin.Services.Security.Health;
using Odin.Services.Security.PasswordRecovery.Shamir;
using Odin.Services.Security.PasswordRecovery.Shamir.ShardRequestApproval;
using Swashbuckle.AspNetCore.Annotations;

namespace Odin.Hosting.UnifiedV2.Security;

/// <summary>
/// The security routes the Chat app may call as well as the owner console, and no other app.
/// </summary>
/// <remarks>
/// Apart from the owner-only controllers on the same paths, as an action's policy adds to its controller's instead of
/// replacing it.  An action here answers the Chat app: nothing that returns a key, a shard or the phrase, or that needs
/// the master key's value, belongs here.
/// </remarks>
[ApiController]
[UnifiedV2Authorize(UnifiedPolicies.OwnerOrChatApp)]
[ApiExplorerSettings(GroupName = "v2")]
public class V2SecurityStatusController(
    OwnerSecurityHealthService securityHealthService,
    ShamirRecoveryService recoveryService,
    TenantConfigService tenantConfigService,
    OwnerAuthenticationService ownerAuthenticationService,
    DnsHealthService dnsHealthService) : OdinControllerBase
{
    [HttpGet(UnifiedApiRouteConstants.SecurityRecovery + "/recovery-info")]
    [SwaggerOperation(Tags = [SwaggerInfo.OwnerSecurity])]
    [NoSharedSecretOnRequest]
    [NoSharedSecretOnResponse]
    public async Task<RecoveryInfo> GetRecoveryInfo([FromQuery] bool live = false)
    {
        return await securityHealthService.GetRecoveryInfo(live, WebOdinContext);
    }

    [HttpGet(UnifiedApiRouteConstants.SecurityRecovery + "/monthly-security-health-report-status")]
    [SwaggerOperation(Tags = [SwaggerInfo.OwnerSecurity])]
    [NoSharedSecretOnRequest]
    [NoSharedSecretOnResponse]
    public async Task<IActionResult> GetSecurityHealthReportStatus()
    {
        var settings = await tenantConfigService.GetTenantSettingsAsync();
        return Ok(settings.SendMonthlySecurityHealthReport);
    }

    [HttpPost(UnifiedApiRouteConstants.SecurityRecovery + "/update-monthly-security-health-report-status")]
    [SwaggerOperation(Tags = [SwaggerInfo.OwnerSecurity])]
    [NoSharedSecretOnRequest]
    [NoSharedSecretOnResponse]
    public async Task<IActionResult> UpdateMonthlyReportStatus([FromQuery] bool enabled = false)
    {
        await tenantConfigService.UpdateMonthlySecurityHealthReportAsync(enabled, WebOdinContext);
        return Ok();
    }

    [HttpGet(UnifiedApiRouteConstants.SecurityRecovery + "/shard-request-list")]
    [SwaggerOperation(Tags = [SwaggerInfo.OwnerSecurity])]
    public async Task<List<ShardApprovalRequest>> GetShardRequestList()
    {
        return await recoveryService.GetShardRequestList(WebOdinContext);
    }

    [HttpPost(UnifiedApiRouteConstants.SecurityRecovery + "/reject-shard-request")]
    [SwaggerOperation(Tags = [SwaggerInfo.OwnerSecurity])]
    public async Task<IActionResult> RejectShardRequest([FromBody] RejectShardRequest request)
    {
        await recoveryService.RejectShardRequest(request.ShardId, request.OdinId, WebOdinContext);
        return Ok();
    }

    [HttpGet(UnifiedApiRouteConstants.Security + "/account-status")]
    [SwaggerOperation(Tags = [SwaggerInfo.OwnerSecurity])]
    public async Task<AccountStatusResponse> GetAccountStatus()
    {
        return await ownerAuthenticationService.GetAccountStatusAsync(WebOdinContext);
    }

    /// <summary>DNS and DNSSEC health: V2 of <c>OwnerDnsHealthController</c>, read-only.</summary>
    [HttpGet(UnifiedApiRouteConstants.Dns + "/status")]
    [SwaggerOperation(Tags = [SwaggerInfo.OwnerSecurity])]
    public async Task<IActionResult> GetDnsStatus()
    {
        var domain = WebOdinContext.Tenant.AsciiDomain;
        var result = await dnsHealthService.GetDnsHealthAsync(domain, HttpContext.RequestAborted);
        return new JsonResult(result);
    }
}
