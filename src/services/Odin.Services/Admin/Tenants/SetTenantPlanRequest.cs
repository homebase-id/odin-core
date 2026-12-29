using System.ComponentModel.DataAnnotations;

namespace Odin.Services.Admin.Tenants;
#nullable enable

/// <summary>
/// An identity's plan and what it gives (docs/hosting-plans.md). What is left out keeps the
/// identity's current value.
/// </summary>
public class SetTenantPlanRequest
{
    /// <summary>
    /// The hosting provider's plan, a label; required
    /// </summary>
    [Required]
    public string? PlanId { get; set; }

    /// <summary>
    /// Bytes the identity may store; more than 0
    /// </summary>
    public long? QuotaBytes { get; set; }

    public bool? PublicWebPresence { get; set; }

    /// <summary>
    /// Whether the identity may have email
    /// </summary>
    public bool? EmailEnabled { get; set; }

    /// <summary>
    /// Email aliases the identity may have; not negative
    /// </summary>
    public int? EmailAliasLimit { get; set; }
}

public class SetTenantPlanResponse
{
    public string? PreviousPlanId { get; set; }

    /// <summary>The quota it had stored before; null for the host's default</summary>
    public long? PreviousQuotaBytes { get; set; }

    public bool? PreviousPublicWebPresence { get; set; }
}
