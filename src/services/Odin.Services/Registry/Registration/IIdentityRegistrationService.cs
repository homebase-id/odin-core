using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Odin.Core.Util;
using Odin.Services.Configuration;
using Odin.Services.Dns;

namespace Odin.Services.Registry.Registration;

public enum CreateOwnDomainZoneResult
{
    /// <summary>The zone exists: created now or already present</summary>
    Created,

    /// <summary>Zone hosting is not configured on this deployment (permanent)</summary>
    NotConfigured,

    /// <summary>The domain lies inside a zone we already host; a child zone would shadow it (permanent)</summary>
    ShadowsHostedZone,

    /// <summary>
    /// A zone for this exact domain already exists in PowerDNS but does not belong to this
    /// environment (no local registration and its records are not ours) - e.g. it serves a
    /// live identity in another environment sharing the same DNS server (permanent)
    /// </summary>
    ZoneAlreadyHosted,

    /// <summary>No proof of domain control yet - retry after DNS setup (transient)</summary>
    ControlNotProven,
}

/// <summary>
/// Handles registration of a new domain identities; including creating SSL certificates.
/// Full identity domains are typed as <see cref="AsciiDomainName"/> - valid and lowercased
/// by construction; callers convert (and thereby validate) at their boundary.
/// </summary>
public interface IIdentityRegistrationService
{
    Task<string> LookupZoneApexAsync(AsciiDomainName domain, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a list of domains managed by this identity host.
    /// </summary>
    /// <returns></returns>
    Task<List<OdinConfiguration.RegistrySection.ManagedDomainApex>> GetManagedDomainApexes();
    
    /// <summary>
    /// Returns the required <see cref="DnsConfig"/> for the domain
    /// </summary>
    /// <param name="domain"></param>
    /// <returns></returns>
    Task<List<DnsConfig>> GetDnsConfiguration(AsciiDomainName domain);

    /// <summary>
    /// Verifies if DNS records are correctly configured using authoritative name servers
    /// </summary>
    /// <returns></returns>
    Task<(bool, List<DnsConfig>)> GetAuthoritativeDomainDnsStatus(AsciiDomainName domain, CancellationToken cancellationToken = default);


    /// <summary>
    /// Verifies if DNS records are correctly configured using external name servers
    /// </summary>
    /// <returns></returns>
    Task<(bool, List<DnsConfig>)> GetExternalDomainDnsStatus(AsciiDomainName domain, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Create identity on own or managed domain. Its plan, quota and public web presence come only from the
    /// invitation code; without them it has no plan and the host's default quota (docs/hosting-plans.md).
    /// </summary>
    /// <param name="signupPassId">From <see cref="RequestSignupPassAsync"/>; used up here, and given back if creating fails</param>
    /// <returns>First-run token</returns>
    Task<Guid> CreateIdentityOnDomainAsync(AsciiDomainName domain, string email, string invitationCode, string signupPassId);

    /// <summary>
    /// Whether the visitor could sign up now, for the page to show its form or not. Counts nothing (docs/signup-guard.md).
    /// </summary>
    Task<SignupAnswer> CheckSignupAsync(string ip, string signupPassId);

    /// <summary>
    /// Whether the name could still become an identity here, by the registry alone. Its DNS may be made already: the visitor
    /// whose it is may be asking for a new pass.
    /// </summary>
    Task<bool> CanSignUpWithAsync(AsciiDomainName domain);

    /// <summary>
    /// Asks for the pass that creating this name needs, which counts towards the limits (docs/signup-guard.md)
    /// </summary>
    Task<SignupPass> RequestSignupPassAsync(AsciiDomainName domain, string ip, string signupPassId, string invitationCode);

    /// <summary>
    /// Throws unless the pass is good for this name; does not use it up. Before any DNS is made for a sign-up.
    /// </summary>
    Task AssertSignupPassAsync(AsciiDomainName domain, string signupPassId);
    
    //
    // Managed Domain
    //
    
    Task<bool> IsManagedDomainAvailable(string prefix, string apex, CancellationToken cancellationToken = default);
    public Task DeleteManagedDomain(string prefix, string apex);
    public Task CreateManagedDomain(string prefix, string apex);

    /// <summary>
    /// (Re)writes a managed domain's records in the apex zone; idempotent, no
    /// prefix-label assert - the CLI backfill applies new record types with this.
    /// </summary>
    public Task EnsureManagedDomainRecords(string prefix, string apex);

    /// <summary>
    /// Points one identity's DNS at this host: its own rrsets (A, capi, file and, while tenant mail is on, the
    /// mail set) as this host's configuration has them, at <paramref name="ttl"/>. Nothing else in the zone is
    /// touched. Returns each rrset as the zone has it and as it would be; writes the changed ones, all at once,
    /// only if <paramref name="commit"/>. Throws <see cref="Odin.Core.Exceptions.OdinSystemException"/> when the
    /// identity's DNS is not in our zones.
    /// </summary>
    public Task<List<IdentityDnsChange>> RepointIdentityDnsAsync(AsciiDomainName domain, int ttl, bool commit);

    /// <summary>
    /// Deletes one identity's DNS, only if it points at this host: its rrsets and DKIM TXTs in the shared apex zone for a
    /// managed domain, its whole zone for an own domain. Returns the identity's rrsets as the zone has them; deletes only
    /// if <paramref name="commit"/>. Throws <see cref="Odin.Core.Exceptions.OdinSystemException"/> when the DNS is not in
    /// our zones or points elsewhere (after a move it is the other host's).
    /// </summary>
    public Task<List<DnsRrset>> DeleteIdentityDnsAsync(AsciiDomainName domain, bool commit);
    
    //
    // Own Domain
    //

    public Task<bool> IsOwnDomainAvailable(AsciiDomainName domain);
    public Task DeleteOwnDomain(AsciiDomainName domain);

    /// <summary>
    /// True when we can host DNS zones for own-domains (PowerDNS + nameservers configured).
    /// </summary>
    bool CanHostOwnDomainZones { get; }

    /// <summary>
    /// Pre-provisions the DNS zone for an own-domain in our PowerDNS so the user can
    /// delegate to our nameservers now or later. Idempotent; no-op when zone hosting
    /// is not configured. Requires proof of domain control (registered identity,
    /// delegation to our nameservers at the parent, or valid manual DNS records) and
    /// refuses domains inside zones we already host.
    /// </summary>
    Task<CreateOwnDomainZoneResult> CreateOwnDomainZone(AsciiDomainName domain, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when a zone for the own-domain exists in our PowerDNS. Read-only probe
    /// (used by the CLI dry-run); false when zone hosting is not configured.
    /// </summary>
    Task<bool> OwnDomainZoneExists(AsciiDomainName domain);

    /// <summary>
    /// Best-effort removal of an own-domain's zone. Never throws.
    /// </summary>
    Task DeleteOwnDomainZone(AsciiDomainName domain);

    /// <summary>
    /// DNSSEC state of an own-domain's hosted zone: whether it is signed, whether the
    /// parent can carry a DS, and whether the published DS matches our keys.
    /// Read-only; see docs/byod-dnssec-plan.md.
    /// </summary>
    Task<DnssecStatusResult> GetDnssecStatusAsync(AsciiDomainName domain, CancellationToken cancellationToken = default);


    /// <summary>
    /// Writes per-tenant on-activation records (e.g. the DKIM TXT set) into wherever the
    /// tenant's records live (managed apex zone or own hosted zone). Returns false when
    /// the tenant's DNS is not ours to write - surface the records as instructions instead.
    /// </summary>
    Task<bool> WriteOnActivationRecords(AsciiDomainName domain, List<DnsConfig> records);

    /// <summary>
    /// Delete counterpart of <see cref="WriteOnActivationRecords"/> (deactivation and
    /// managed-domain tenant deletion).
    /// </summary>
    Task<bool> DeleteOnActivationRecords(AsciiDomainName domain, List<DnsConfig> records);
    
    //
    // OldHelpers
    //
    Task<bool> CanConnectToHostAndPort(AsciiDomainName domain, int port);
    Task<bool> HasValidCertificate(AsciiDomainName domain);

    /// <summary>
    /// Whether signing up takes an invitation code.
    /// </summary>
    /// <exception cref="OdinRetryLaterException">The invitation-code service, which has the switch, could not be asked</exception>
    Task<bool> IsInvitationCodeNeeded();

    /// <summary>
    /// Whether this host knows invitation codes at all: one can be entered then, needed or not, and must be valid
    /// </summary>
    bool TakesInvitationCodes { get; }

    /// <summary>
    /// Determines if the invitation code is valid
    /// </summary>
    Task<bool> IsValidInvitationCode(string code);

    /// <summary>
    /// The check before <see cref="CreateIdentityOnDomainAsync"/>: like <see cref="IsValidInvitationCode"/>, except a
    /// code for the invitation-code service is only checked for its shape. Using it, which creating does, is the
    /// real check, so asking the service first as well would be a wasted round trip.
    /// </summary>
    Task<bool> IsInvitationCodeWorthUsing(string code);

    /// <summary>
    /// Determines if the invitation code grants a public web presence.
    /// True unless the code is configured in Registry:InvitationCodesWithoutPublicWebPresence, or there is none on a host
    /// with the invitation-code service: verifying, or a plan, then turns it on.
    /// </summary>
    Task<bool> CodeGrantsPublicWebPresence(string code);
}

