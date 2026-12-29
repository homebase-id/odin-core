using System.Threading.Tasks;
using Autofac;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Odin.Services.Admin.Tenants;
using Odin.Services.Configuration;
using Odin.Services.Registry;
using Odin.Services.Tenant.Container;

#nullable enable

namespace Odin.Hosting.Controllers.PlanService;

/// <summary>
/// For the hosting company's account service (raven-hosting), which sells bigger plans: read an identity's plan, and set it after
/// a payment (docs/hosting-plans.md section 9). On the provisioning domain, with the account service key
/// (Registry:AccountService:ApiKey); it can do nothing else, unlike the admin key. 404 for an identity not on this
/// host, which is how the service learns where an identity lives.
/// It answers what the identity has, not what the service last set: someone may have changed it here since, and the
/// service shows the owner what they really have, and how much of it they use.
/// </summary>
[ApiController]
[Route(PlanServiceApiPathConstants.BasePathV1 + "/identities/{domain}")]
[ServiceFilter(typeof(PlanServiceRestrictedAttribute))]
[ApiExplorerSettings(IgnoreApi = true)]
public class PlanServiceController(
    ITenantAdmin tenantAdmin,
    IIdentityRegistry identityRegistry,
    IMultiTenantContainer tenantContainer,
    OdinConfiguration configuration,
    ILogger<PlanServiceController> logger) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<PlanServiceIdentity>> GetIdentity(string domain)
    {
        var registration = await identityRegistry.GetAsync(domain);
        return registration == null ? NotFound() : await IdentityFromAsync(registration);
    }

    /// <summary>
    /// Sets the identity's plan and, when given, what it gives; left out, a value stays as it is. 400 for an
    /// empty plan Id, a quota that is not more than 0 or a negative alias limit. Setting what it already has changes
    /// nothing, so the service can retry until it hears back.
    /// </summary>
    [HttpPut("plan")]
    public async Task<ActionResult<PlanServiceIdentity>> SetPlan(string domain, [FromBody] SetPlanServicePlanRequest request)
    {
        var previous = await tenantAdmin.SetTenantPlanAsync(domain, request.PlanId!, request.QuotaBytes, request.PublicWebPresence,
            request.EmailEnabled, request.EmailAliasLimit);
        if (previous == null)
        {
            return NotFound();
        }

        // A request value left out (null) is unchanged; a previous value of null was the host's default
        logger.LogInformation(
            "Account service set {domain} to plan {planId}, quota {quota}, public web presence {publicWebPresence}, " +
            "email {emailEnabled}, email aliases {emailAliasLimit} (was {previous}), reference {reference}",
            domain, request.PlanId!.Trim(), request.QuotaBytes, request.PublicWebPresence,
            request.EmailEnabled, request.EmailAliasLimit, previous, request.Reference);

        var registration = await identityRegistry.GetAsync(domain);
        return registration == null ? NotFound() : await IdentityFromAsync(registration);
    }

    // What the owner sees on their own plan page (TenantQuotaGuard.GetPlanAsync): the same quota rule, the same usage
    // (up to a minute old) and the same "full". In a child of the identity's scope, so it doesn't share a DB connection
    // with the identity's background services
    private async Task<PlanServiceIdentity> IdentityFromAsync(IdentityRegistration registration)
    {
        await using var scope = tenantContainer.GetTenantScope(registration.PrimaryDomainName).BeginLifetimeScope("PlanService");
        var plan = await scope.Resolve<TenantQuotaGuard>().GetPlanAsync();
        return new PlanServiceIdentity
        {
            Domain = registration.PrimaryDomainName,
            PlanId = plan.Id,
            QuotaBytes = plan.Storage.QuotaBytes,
            PublicWebPresence = plan.PublicWebPresence,
            EmailEnabled = configuration.HostingProvider.EmailEnabledFor(registration.EmailEnabled),
            EmailAliasLimit = configuration.HostingProvider.EmailAliasLimitFor(registration.EmailAliasLimit),
            UsedBytes = plan.Storage.UsedBytes,
            IsOverQuota = plan.Storage.IsOverQuota,
        };
    }
}

public class PlanServiceIdentity
{
    public string Domain { get; init; } = "";

    /// <summary>The plan on the identity's registration, a label; null when it has none</summary>
    public string? PlanId { get; init; }

    /// <summary>The quota in effect: the identity's own, or the host's default</summary>
    public long QuotaBytes { get; init; }

    public bool PublicWebPresence { get; init; }

    /// <summary>Whether it may have email: the identity's own value, or the host's default</summary>
    public bool EmailEnabled { get; init; }

    /// <summary>The email aliases it may have: the identity's own limit, or the host's default</summary>
    public int EmailAliasLimit { get; init; }

    /// <summary>What it stores now, against the quota; up to a minute old</summary>
    public long UsedBytes { get; init; }

    /// <summary>At or over its quota, or marked out of quota by an admin: new payloads are refused</summary>
    public bool IsOverQuota { get; init; }
}

/// <summary>
/// The admin's plan request (<see cref="SetTenantPlanRequest"/>), plus the account service's reference
/// </summary>
public class SetPlanServicePlanRequest : SetTenantPlanRequest
{
    /// <summary>The service's own reference for why, e.g. its payment id; logged, so a change can be traced back</summary>
    public string? Reference { get; init; }
}
