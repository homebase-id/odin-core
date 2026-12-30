using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core.Exceptions;
using Odin.Core.Http;
using Odin.Core.Identity;
using Odin.Core.Storage.Concurrency;
using Odin.Core.Util;
using Odin.Services.Configuration;
using Odin.Services.Dns;
using Odin.Services.Email.Dkim;
using Odin.Services.Dns.PowerDns;
using Odin.Services.JobManagement;

namespace Odin.Services.Registry.Registration;

#nullable enable

/// <summary>
/// Handles creating an identity on this host
/// </summary>
public class IdentityRegistrationService : IIdentityRegistrationService
{
    private readonly ILogger<IdentityRegistrationService> _logger;
    private readonly IIdentityRegistry _registry;
    private readonly OdinConfiguration _configuration;
    private readonly IDnsRestClient _dnsRestClient;
    private readonly IDynamicHttpClientFactory _httpClientFactory;
    private readonly IDnsLookupService _dnsLookupService;
    private readonly IJobManager _jobManager;
    private readonly InvitationCodeServiceClient _invitationCodes;
    private readonly SignupGuardClient _signupGuard;
    private readonly INodeLock _nodeLock;

    public IdentityRegistrationService(
        ILogger<IdentityRegistrationService> logger,
        IIdentityRegistry registry,
        OdinConfiguration configuration,
        IDnsRestClient dnsRestClient,
        IDynamicHttpClientFactory httpClientFactory,
        IDnsLookupService dnsLookupService,
        IJobManager jobManager,
        InvitationCodeServiceClient invitationCodes,
        SignupGuardClient signupGuard,
        INodeLock nodeLock)
    {
        _logger = logger;
        _configuration = configuration;
        _registry = registry;
        _dnsRestClient = dnsRestClient;
        _httpClientFactory = httpClientFactory;
        _dnsLookupService = dnsLookupService;
        _jobManager = jobManager;
        _invitationCodes = invitationCodes;
        _signupGuard = signupGuard;
        _nodeLock = nodeLock;
    }

    //

    public async Task<bool> CanConnectToHostAndPort(AsciiDomainName domain, int port)
    {
        try
        {
            // SEB:TODO will we get a TIME_WAIT problem here?
            using var tcpClient = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await tcpClient.ConnectAsync(domain.DomainName, port, cts.Token);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    //

    public async Task<bool> HasValidCertificate(AsciiDomainName domain)
    {
        var httpClient = _httpClientFactory.CreateClient($"{nameof(IdentityRegistrationService)}:{domain}", cfg =>
        {
            cfg.HandlerLifetime = TimeSpan.FromSeconds(5); // Short-lived to deal with DNS changes
            cfg.AllowUntrustedServerCertificate =
                _configuration.CertificateRenewal.UseCertificateAuthorityProductionServers == false;
        });
        try
        {
            await httpClient.GetAsync($"https://{domain}:{_configuration.Host.DefaultHttpsPort}");
            return true;
        }
        catch (Exception e)
        {
            var message = e.InnerException?.Message ?? e.Message;
            _logger.LogDebug("IdentityRegistrationService:HasValidCertificate: {message}", message);
            return false;
        }
    }

    //

    public Task<string> LookupZoneApexAsync(AsciiDomainName domain, CancellationToken cancellationToken = default)
    {
        return _dnsLookupService.LookupZoneApexAsync(domain, cancellationToken);
    }

    //

    public Task<List<OdinConfiguration.RegistrySection.ManagedDomainApex>> GetManagedDomainApexes()
    {
        // Only return list of managed apexes if we have DNS server config
        var noDnsServerConfig =
            string.IsNullOrEmpty(_configuration.Registry.PowerDnsApiKey) &&
            string.IsNullOrEmpty(_configuration.Registry.PowerDnsHostAddress);

        if (noDnsServerConfig)
        {
            return Task.FromResult(new List<OdinConfiguration.RegistrySection.ManagedDomainApex>());
        }

        return Task.FromResult(_configuration.Registry.ManagedDomainApexes);
    }

    //

    public Task<List<DnsConfig>> GetDnsConfiguration(AsciiDomainName domain)
    {
        return Task.FromResult(_dnsLookupService.GetDnsConfiguration(domain));
    }

    //

    //
    // Managed Domain
    //

    public async Task<bool> IsManagedDomainAvailable(string prefix, string apex, CancellationToken cancellationToken = default)
    {
        if (_configuration.Registry.ManagedDomainApexes.Count == 0)
        {
            return false;
        }

        var domain = prefix + "." + apex;

        if (!AsciiDomainNameValidator.TryValidateDomain(domain))
        {
            return false;
        }

        // Identity already exists or domain path clash?
        if (false == await _registry.CanAddNewRegistration(domain))
        {
            return false;
        }

        return await _dnsLookupService.IsManagedDomainAvailableAsync(prefix, apex, cancellationToken);
    }

    //

    public async Task<List<IdentityDnsChange>> RepointIdentityDnsAsync(AsciiDomainName domain, int ttl, bool commit)
    {
        var domainName = domain.DomainName;
        if (FindManagedApex(domainName) == null && IsManagedDomain(domainName))
        {
            throw new OdinSystemException($"{domainName} is a managed apex, not an identity");
        }

        if (await IdentityZoneAsync(domain) is not var (zoneId, nameOf))
        {
            throw new OdinSystemException($"{domainName} has no zone in our DNS: its records are the owner's to change");
        }

        // What WriteDnsRecords writes, as the zone stores it (see the record dispatch below). Grouped, since a
        // name can hold several MX records.
        var desired = _dnsLookupService.GetDnsConfiguration(domain)
            .Where(record => record.Type is not ("ALIAS" or "NS"))
            .GroupBy(record => (Name: PowerDnsRestClient.RecordName(zoneId, nameOf(record)), record.Type))
            .Select(rrset => new DnsRrset(rrset.Key.Name, rrset.Key.Type, ttl, rrset.Select(record => record.Type switch
            {
                "A" => record.Value,
                "CNAME" or "MX" => record.Value + ".",
                "TXT" => PowerDnsRestClient.ToTxtContent(record.Value),
                _ => throw new OdinSystemException($"Unsupported record: {record.Type}")
            }).ToList()))
            .ToList();

        var zone = await _dnsRestClient.GetZone(zoneId);
        var current = (zone.rrsets ?? [])
            .ToDictionary(
                rrset => (rrset.name.ToLowerInvariant(), rrset.type),
                rrset => new DnsRrset(rrset.name, rrset.type, rrset.ttl, rrset.records.Select(record => record.content).ToList()));

        var changes = desired
            .Select(rrset => new IdentityDnsChange(current.GetValueOrDefault((rrset.Name, rrset.Type)), rrset))
            .ToList();

        var changed = changes.Where(change => change.Changes).Select(change => change.Desired).ToList();
        if (commit && changed.Count > 0)
        {
            await _dnsRestClient.ReplaceRrsets(zoneId, changed);
            _logger.LogInformation("Pointed {count} rrset(s) of {domain} at this host", changed.Count, domainName);
        }

        return changes;
    }

    //

    public async Task<List<DnsRrset>> DeleteIdentityDnsAsync(AsciiDomainName domain, bool commit)
    {
        // Whose DNS it is, as CreateOwnDomainZone decides for a zone: each host writes its own apex A record
        var plan = await RepointIdentityDnsAsync(domain, PowerDnsRestClient.DefaultTtl, commit: false);
        var apexA = plan.Single(change => change.Desired.Type == "A").Current;
        if (apexA == null || !IsThisHostsApexA(apexA.Contents))
        {
            throw new OdinSystemException(
                $"{domain.DomainName} points at {(apexA == null ? "nothing" : string.Join(", ", apexA.Contents))}, not at this host " +
                $"({_configuration.Registry.DnsConfigurationSet.ApexARecord}): its DNS is not this host's to delete");
        }

        // Unlike a tenant's deletion, deliberate: a failure is the caller's to see
        if (commit && await IdentityZoneAsync(domain) is var (zoneId, nameOf))
        {
            if (FindManagedApex(domain.DomainName) == null)
            {
                await _dnsRestClient.DeleteZone(zoneId); // its DKIM TXTs with it
            }
            else
            {
                await DeleteDnsRecords(zoneId, DkimDnsRecords.DeletionConfigs(domain.DomainName), nameOf);
                await DeleteDnsRecords(zoneId, _dnsLookupService.GetDnsConfiguration(domain), nameOf);
            }

            _logger.LogInformation("Deleted the DNS of {domain}", domain.DomainName);
        }

        return plan.Where(change => change.Current != null).Select(change => change.Current!).ToList();
    }

    //

    public async Task CreateManagedDomain(string prefix, string apex)
    {
        var domain = new AsciiDomainName(prefix + "." + apex); // ctor validates

        _logger.LogInformation("Creating managed domain {domain}", domain);

        _dnsLookupService.AssertManagedDomainApexAndPrefix(prefix, apex);

        await EnsureManagedDomainRecords(prefix, apex);

        _logger.LogInformation("Created managed domain {domain}", domain);
    }

    //

    /// <summary>
    /// (Re)writes a managed domain's records in the apex zone (REPLACE semantics, so
    /// re-running converges - the CLI backfill uses this to apply new record types to
    /// existing tenants). Deliberately no prefix-label assert: the configured label
    /// count may have changed since the tenant signed up.
    /// </summary>
    public async Task EnsureManagedDomainRecords(string prefix, string apex)
    {
        var domain = new AsciiDomainName(prefix + "." + apex); // ctor validates

        var dnsConfig = _dnsLookupService.GetDnsConfiguration(domain);
        await WriteDnsRecords(apex + ".", dnsConfig, ManagedName(prefix));
    }

    //

    public async Task DeleteManagedDomain(string prefix, string apex)
    {
        var domain = new AsciiDomainName(prefix + "." + apex); // ctor validates
        _dnsLookupService.AssertManagedDomainApexAndPrefix(prefix, apex);

        await _registry.DeleteRegistration(domain.DomainName);

        var dnsConfig = _dnsLookupService.GetDnsConfiguration(domain);
        await DeleteDnsRecords(apex + ".", dnsConfig, ManagedName(prefix));
    }

    //

    /// <summary>
    /// Writes per-tenant on-activation records (e.g. the DKIM TXT set) into wherever
    /// the tenant's DNS records live: prefixed into the shared apex zone for managed
    /// domains, into the tenant's own hosted zone otherwise. Returns false when the
    /// tenant's DNS is not ours to write (manual-records/BYOD, or this host has no
    /// PowerDNS access) - the caller then surfaces the records as instructions.
    /// </summary>
    public async Task<bool> WriteOnActivationRecords(AsciiDomainName domain, List<DnsConfig> records)
    {
        return await DispatchOnActivationRecords(domain, records, WriteDnsRecords);
    }

    /// <summary>
    /// The delete counterpart of <see cref="WriteOnActivationRecords"/> (tenant
    /// deletion / deactivation). Note that own-domain tenant deletion removes the
    /// whole zone anyway; this matters for managed domains, whose on-activation
    /// records would otherwise linger in the shared apex zone.
    /// </summary>
    public async Task<bool> DeleteOnActivationRecords(AsciiDomainName domain, List<DnsConfig> records)
    {
        return await DispatchOnActivationRecords(domain, records, DeleteDnsRecords);
    }

    private async Task<bool> DispatchOnActivationRecords(
        AsciiDomainName domain,
        List<DnsConfig> records,
        Func<string, List<DnsConfig>, Func<DnsConfig, string>, Task> dispatch)
    {
        if (FindManagedApex(domain.DomainName) != null && string.IsNullOrEmpty(_configuration.Registry.PowerDnsApiKey))
        {
            return false;
        }

        // A failed probe (PowerDNS unreachable or placeholder-configured) degrades to
        // the instructions path rather than failing activation - activation is
        // idempotent and the periodic verification flags missing records later
        (string zoneId, Func<DnsConfig, string> nameOf)? zone;
        try
        {
            zone = await IdentityZoneAsync(domain);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Cannot probe for a hosted zone for {domain}; treating its records as not writable", domain);
            return false;
        }

        if (zone is not var (zoneId, nameOf))
        {
            return false;
        }

        await dispatch(zoneId, records, nameOf);
        return true;
    }

    // Whose records these are: each host (environment) writes its own apex A value, so an identity's apex A tells
    // whether its DNS is this host's
    private bool IsThisHostsApexA(IEnumerable<string> apexA) => apexA.Contains(_configuration.Registry.DnsConfigurationSet.ApexARecord);

    // Which zone holds an identity's records, and each record's name in it: the shared apex zone under the
    // tenant's prefix for a managed domain, or the domain's own zone if we host it. Null when neither is ours.
    private async Task<(string zoneId, Func<DnsConfig, string> nameOf)?> IdentityZoneAsync(AsciiDomainName domain)
    {
        var domainName = domain.DomainName;
        if (FindManagedApex(domainName) is { } apex)
        {
            return (apex + ".", ManagedName(domainName[..^(apex.Length + 1)]));
        }

        return await OwnDomainZoneExists(domain) ? (domainName + ".", record => record.Name) : null;
    }

    //
    // Record dispatch - where a DnsConfig record type maps to rrset writes.
    // ALL populate/delete paths (own-domain zones, managed domains, tenant-deletion
    // cleanup, CLI backfills) go through these two methods. RepointIdentityDnsAsync plans
    // the same rrsets with the same mapping in one expression: a new record type is added
    // in both (it throws there too until it is). nameOf maps a record to its rrset name in the target zone:
    // own-domain zones use record.Name as-is (empty = apex); managed domains append
    // the tenant prefix (ManagedName).
    //

    private static Func<DnsConfig, string> ManagedName(string prefix)
    {
        return record => record.Name != "" ? record.Name + "." + prefix : prefix;
    }

    private async Task WriteDnsRecords(string zoneId, List<DnsConfig> dnsConfig, Func<DnsConfig, string> nameOf)
    {
        // An MX rrset REPLACE swaps the whole set, so all of a name's MX values must go
        // in ONE call - group first; MX is skipped in the per-record dispatch below
        foreach (var mxGroup in dnsConfig.Where(x => x.Type == "MX").GroupBy(nameOf))
        {
            await _dnsRestClient.CreateMxRecords(zoneId, mxGroup.Key, mxGroup.Select(x => x.Value + "."));
        }

        foreach (var record in dnsConfig)
        {
            var name = nameOf(record);
            if (record.Type == "A")
            {
                await _dnsRestClient.CreateARecords(zoneId, name, new[] { record.Value });
            }
            else if (record.Type == "CNAME")
            {
                await _dnsRestClient.CreateCnameRecords(zoneId, name, record.Value + ".");
            }
            else if (record.Type == "TXT")
            {
                await _dnsRestClient.CreateTxtRecords(zoneId, name, new[] { record.Value });
            }
            else if (record.Type is "ALIAS" or "NS" or "MX")
            {
                // IGNORE - ALIAS is an instruction for third-party DNS hosts only (in our
                // own zones the apex A record is authoritative); NS entries describe
                // delegation of own-domains (created by CreateZone) and never apply to
                // managed domains; MX was grouped and written above
            }
            else
            {
                // Sanity
                throw new OdinSystemException($"Unsupported record: {record.Type}");
            }
        }
    }

    private async Task DeleteDnsRecords(string zoneId, List<DnsConfig> dnsConfig, Func<DnsConfig, string> nameOf)
    {
        foreach (var record in dnsConfig)
        {
            var name = nameOf(record);
            if (record.Type == "A")
            {
                await _dnsRestClient.DeleteARecords(zoneId, name);
            }
            else if (record.Type == "CNAME")
            {
                await _dnsRestClient.DeleteCnameRecords(zoneId, name);
            }
            else if (record.Type == "MX")
            {
                // Deletes the whole rrset; repeating per MX value is a harmless no-op
                await _dnsRestClient.DeleteMxRecords(zoneId, name);
            }
            else if (record.Type == "TXT")
            {
                await _dnsRestClient.DeleteTxtRecords(zoneId, name);
            }
            else if (record.Type is "ALIAS" or "NS")
            {
                // IGNORE - see WriteDnsRecords
            }
            else
            {
                // Sanity
                throw new OdinSystemException($"Unsupported record: {record.Type}");
            }
        }
    }

    //
    // Own Domain
    //

    public async Task<bool> IsOwnDomainAvailable(AsciiDomainName domain)
    {
        // Managed apexes (and anything under them) are never "own domains": they are
        // provisioned through the managed-domain flow, and an own-domain zone for one
        // would shadow the apex zone we host
        if (IsManagedDomain(domain.DomainName))
        {
            return false;
        }

        // Identity already exists or domain path clash?
        return await _registry.CanAddNewRegistration(domain.DomainName);

        // SEB:NOTE below removed for now since it's taking too big a toll on the system when called for each key press
        // We can only create new domain if we can find a zone apex
        // var zoneApex = await _dnsLookupService.LookupZoneApex(domain);
        // return !string.IsNullOrEmpty(zoneApex);
    }

    //

    public Task<(bool, List<DnsConfig>)> GetAuthoritativeDomainDnsStatus(AsciiDomainName domain, CancellationToken cancellationToken = default)
    {
        return _dnsLookupService.GetAuthoritativeDomainDnsStatusAsync(domain, cancellationToken: cancellationToken);
    }

    //

    public Task<(bool, List<DnsConfig>)> GetExternalDomainDnsStatus(AsciiDomainName domain, CancellationToken cancellationToken = default)
    {
        return _dnsLookupService.GetExternalDomainDnsStatusAsync(domain, cancellationToken);
    }

    //

    public async Task DeleteOwnDomain(AsciiDomainName domain)
    {
        await _registry.DeleteRegistration(domain.DomainName);
        await DeleteOwnDomainZone(domain);
    }

    //

    /// <summary>
    /// True when we can host DNS zones for own-domains: PowerDNS is configured and
    /// our authoritative nameserver hostnames are known.
    /// </summary>
    public bool CanHostOwnDomainZones =>
        !string.IsNullOrEmpty(_configuration.Registry.PowerDnsApiKey) &&
        _configuration.Registry.DnsConfigurationSet.NameServers.Count > 0;

    //

    /// <summary>
    /// Pre-provisions the DNS zone for an own-domain (apex or subdomain alike) in our PowerDNS,
    /// populated with the same records the user would otherwise create manually. Idempotent.
    ///
    /// Only creates the zone when control of the domain is proven: an identity is already
    /// registered for it, OR the parent zone delegates it to our nameservers, OR its manual
    /// DNS records validate. Without this gate anyone could claim a zone for a domain they
    /// don't own - including subdomains of zones we host ourselves.
    ///
    /// Additionally refuses (defense in depth) any domain that falls inside a zone already
    /// hosted in our PowerDNS: such a child zone would shadow that part of the parent zone
    /// (e.g. a hostile demo.id.pub zone would hijack demo.id.pub away from our id.pub zone).
    /// </summary>
    public async Task<CreateOwnDomainZoneResult> CreateOwnDomainZone(AsciiDomainName domain, CancellationToken cancellationToken = default)
    {
        var domainName = domain.DomainName;

        if (!CanHostOwnDomainZones)
        {
            _logger.LogDebug("Skipping zone creation for {domain}: PowerDNS or nameservers not configured", domain);
            return CreateOwnDomainZoneResult.NotConfigured;
        }

        if (IsManagedDomain(domainName))
        {
            throw new OdinSystemException($"{domainName} is a managed domain; it has no own zone");
        }

        var dns = _configuration.Registry.DnsConfigurationSet;
        var zoneId = domainName + ".";

        // Domain-control proof first: it is the cheap-to-fail gate on an anonymous endpoint
        var isRegistered = await _registry.GetAsync(domainName) != null;
        if (!isRegistered)
        {
            var delegatedToUs = await _dnsLookupService.IsDomainDelegatedToUsAsync(domain, cancellationToken);
            if (!delegatedToUs)
            {
                var (manualRecordsValid, _) =
                    await _dnsLookupService.GetAuthoritativeDomainDnsStatusAsync(domain, cancellationToken: cancellationToken);
                if (!manualRecordsValid)
                {
                    _logger.LogInformation(
                        "Not creating zone {zone} yet: no registered identity, no delegation to us, no valid records",
                        zoneId);
                    return CreateOwnDomainZoneResult.ControlNotProven;
                }
            }
        }

        // Never create a zone inside a zone we already host - it would shadow the parent.
        // Checked via the domain's ancestor suffixes (a handful of ZoneExists lookups)
        // rather than listing every hosted zone.
        for (var ancestor = ParentDomain(domainName); ancestor != null && ancestor.Contains('.'); ancestor = ParentDomain(ancestor))
        {
            if (await _dnsRestClient.ZoneExists(ancestor + "."))
            {
                _logger.LogWarning("Refusing zone {zone}: it would shadow part of hosted zone {existing}",
                    zoneId, ancestor + ".");
                return CreateOwnDomainZoneResult.ShadowsHostedZone;
            }
        }

        if (!await _dnsRestClient.ZoneExists(zoneId))
        {
            _logger.LogInformation("Creating zone {zone}", zoneId);
            await _dnsRestClient.CreateZone(zoneId, dns.NameServers.Select(x => x + ".").ToArray(), dns.SoaAdminEmail);
        }
        else if (!isRegistered)
        {
            // The zone exists but this environment has no registration for the domain. On a
            // DNS server shared between environments this can be another environment's LIVE
            // zone (delegation proof is ambiguous: both environments answer to the same
            // nameserver names), and the REPLACE-populate below would hijack its records.
            // The zone is only ours if its contents already match this environment's values
            // (the normal signup flow: zone created on Validate, identity registered later) -
            // each environment writes its own distinct apex A record, so that is the
            // discriminator. Anything else is refused untouched.
            var zone = await _dnsRestClient.GetZone(zoneId);
            var apexARecords = (zone.rrsets ?? [])
                .Where(x => x.type == "A" && x.name == zoneId)
                .SelectMany(x => x.records)
                .Select(x => x.content)
                .ToList();
            if (!IsThisHostsApexA(apexARecords))
            {
                _logger.LogWarning(
                    "Refusing zone {zone}: it already exists with foreign records (apex A [{a}], ours would be {ours}) " +
                    "and no local registration - it likely belongs to another environment",
                    zoneId, string.Join(',', apexARecords), dns.ApexARecord);
                return CreateOwnDomainZoneResult.ZoneAlreadyHosted;
            }
        }

        // Publish CDS/CDNSKEY (RFC 8078) so parents that scan for them install the DS
        // automatically; harmless elsewhere. Idempotent - re-running (incl. the CLI
        // backfill) converges, exactly like the record REPLACEs below.
        await _dnsRestClient.PublishCdsRecords(zoneId);

        // Populate (REPLACE semantics, so re-running converges on the correct records)
        var dnsConfig = _dnsLookupService.GetDnsConfiguration(domain);
        await WriteDnsRecords(zoneId, dnsConfig, record => record.Name);

        _logger.LogInformation("Created own-domain zone {zone}", zoneId);
        return CreateOwnDomainZoneResult.Created;
    }

    //

    public async Task<bool> OwnDomainZoneExists(AsciiDomainName domain)
    {
        if (!CanHostOwnDomainZones || IsManagedDomain(domain.DomainName))
        {
            return false;
        }
        return await _dnsRestClient.ZoneExists(domain.DomainName + ".");
    }

    //

    /// <summary>
    /// DNSSEC state of an own-domain's hosted zone. The zone-side facts (hosted, our DS
    /// records) come from PowerDNS - this runs on the provisioning host, which operates
    /// the DNS server. The parent-side facts (parent signed, published DS) are generic
    /// public-DNS lookups. Read-only: never creates or repairs anything.
    /// </summary>
    public async Task<DnssecStatusResult> GetDnssecStatusAsync(AsciiDomainName domain, CancellationToken cancellationToken = default)
    {
        if (!await OwnDomainZoneExists(domain))
        {
            return new DnssecStatusResult
            {
                Status = CanHostOwnDomainZones ? DnssecStatus.ZoneNotHosted : DnssecStatus.NotConfigured,
            };
        }

        var ourDsRecords = await _dnsRestClient.GetZoneDsRecords(domain.DomainName + ".");
        var parentZoneSigned = await _dnsLookupService.IsParentZoneSignedAsync(domain, cancellationToken);
        var parentDsRecords = await _dnsLookupService.GetParentDsRecordsAsync(domain, cancellationToken);

        return new DnssecStatusResult
        {
            Status = DnssecStatusResult.ComputeVerdict(ourDsRecords, parentDsRecords, parentZoneSigned),
            OurDsRecords = ourDsRecords,
            ParentDsRecords = parentDsRecords,
            ParentZoneSigned = parentZoneSigned,
        };
    }

    //

    private static string? ParentDomain(string domain)
    {
        var idx = domain.IndexOf('.');
        return idx < 0 ? null : domain[(idx + 1)..];
    }

    //

    //

    /// <summary>
    /// Best-effort removal of an own-domain's zone. Never throws: a DNS cleanup failure
    /// must not block account deletion.
    /// </summary>
    public async Task DeleteOwnDomainZone(AsciiDomainName domain)
    {
        if (!CanHostOwnDomainZones || IsManagedDomain(domain.DomainName))
        {
            return;
        }

        var zoneId = domain.DomainName + ".";
        try
        {
            if (await _dnsRestClient.ZoneExists(zoneId))
            {
                await _dnsRestClient.DeleteZone(zoneId);
                _logger.LogInformation("Deleted own-domain zone {zone}", zoneId);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to delete own-domain zone {zone}; delete it manually", zoneId);
        }
    }

    //

    private bool IsManagedDomain(string domain)
    {
        return FindManagedApex(domain) != null || _configuration.Registry.ManagedDomainApexes
            .Exists(x => domain.Equals(x.Apex, StringComparison.OrdinalIgnoreCase));
    }

    // Longest-suffix match so nested apexes (e.g. id.pub and dev.id.pub) resolve to the
    // most specific zone
    private string? FindManagedApex(string domain)
    {
        return _configuration.Registry.ManagedDomainApexes
            .Where(x => domain.EndsWith("." + x.Apex, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Apex.Length)
            .FirstOrDefault()?.Apex;
    }

    //

    public async Task<Guid> CreateIdentityOnDomainAsync(AsciiDomainName domain, string email, string invitationCode,
        string? signupPassId)
    {
        // One at a time for a name: the loser of two would clean up by name, and so delete what the other just made
        await using var _ = await _nodeLock.LockAsync(NodeLockKey.Create("create-identity", domain.DomainName.ToLowerInvariant()));

        var identity = await _registry.GetAsync(domain.DomainName);
        if (identity != null)
        {
            throw new OdinSystemException($"Identity {domain} already exists");
        }

        var code = NormalizeInvitationCode(invitationCode);
        var startPlan = await _signupGuard.UseAsync(signupPassId, domain, withoutCode: code == null);

        // A code from the invitation-code service is used up here, not when it was checked: two signups
        // racing for its last use must not both get it. Codes from config are not counted.
        InvitationCodeUse? used = null;
        if (code != null && IsServiceCode(code))
        {
            try
            {
                used = await _invitationCodes.TryUseAsync(code, domain.DomainName)
                       ?? throw new OdinClientException("Invalid or expired Invitation Code");
            }
            catch (Exception)
            {
                await _signupGuard.TryUndoUseAsync(signupPassId, domain, code == null);
                throw;
            }
        }

        var plan = used?.ToSignupPlan() ?? startPlan;
        var request = new IdentityRegistrationRequest()
        {
            Id = null, // Sanity
            OdinId = new OdinId(domain),
            Email = email,
            // The service gives the plan, by the code or for having none, never the signup request. What the plan gives
            // comes with it; without it, the host's defaults and the public web presence a configured code (or none) gives.
            PlanId = plan?.PlanId,
            QuotaBytes = plan?.QuotaBytes > 0 ? plan.QuotaBytes : null,
            EmailEnabled = plan?.EmailEnabled,
            EmailAliasLimit = plan?.EmailAliasLimit >= 0 ? plan.EmailAliasLimit : null,
            IsCertificateManaged = false, //TODO
            EnablePublicWebPresence = plan?.PublicWebPresence ?? await CodeGrantsPublicWebPresence(code ?? ""),
            Invitation = used?.ToRegistrationInvitation() ?? (code != null ? new RegistrationInvitation(code, null, null) : null),
        };

        try
        {
            var firstRunToken = await _registry.AddRegistration(request);

            // Ensure the domain's zone exists so the owner can switch to NS delegation
            // later (no-op for managed domains and unconfigured hosts). Ownership is
            // proven at this point: the registration exists and DNS validation passed.
            // Best-effort - a DNS host hiccup must not fail the signup.
            if (!IsManagedDomain(domain.DomainName))
            {
                try
                {
                    await CreateOwnDomainZone(domain);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Failed to create zone for {domain}; run create-own-domain-zones to backfill", domain);
                }
            }

            // Queue background job to send email
            if (_configuration.Email.Relay.SendsSystemMail)
            {
                var job = _jobManager.NewJob<SendProvisioningCompleteEmailJob>();
                job.Data = new SendProvisioningCompleteEmailJobData
                {
                    Domain = domain.DomainName,
                    Email = email,
                    FirstRunToken = firstRunToken.ToString(),
                };

                await _jobManager.ScheduleJobAsync(job, new JobSchedule
                {
                    RunAt = DateTimeOffset.Now.AddSeconds(1),
                    MaxAttempts = 20,
                    RetryDelay = TimeSpan.FromMinutes(1),
                    OnSuccessDeleteAfter = TimeSpan.FromMinutes(1),
                    OnFailureDeleteAfter = TimeSpan.FromMinutes(1),
                });
            }

            return firstRunToken;
        }
        catch (Exception)
        {
            await Task.WhenAll(
                _signupGuard.TryUndoUseAsync(signupPassId, domain, code == null),
                used != null ? _invitationCodes.TryUndoUseAsync(used.Code, domain.DomainName) : Task.CompletedTask);
            await _registry.DeleteRegistration(domain.DomainName);
            // The zone may have been created above (or earlier during DNS validation);
            // without a registration nothing else reclaims it (there is no prune sweep)
            await DeleteOwnDomainZone(domain);
            throw;
        }
    }

    //

    public async Task<SignupCheck> CheckSignupAsync(string ip, string? signupPassId)
    {
        var (answer, codeRequired) = await _signupGuard.CheckAsync(ip, signupPassId);
        return new SignupCheck(answer, TakesInvitationCodes && codeRequired, TakesInvitationCodes);
    }

    //

    public Task<SignupPass> RequestSignupPassAsync(AsciiDomainName domain, string ip, string? signupPassId, string? invitationCode)
    {
        // A code of this host's own configuration stays here
        var code = NormalizeInvitationCode(invitationCode);
        return _signupGuard.RequestAsync(domain, !IsManagedDomain(domain.DomainName), ip, signupPassId,
            code != null && IsServiceCode(code) ? code : null);
    }

    //

    public async Task<bool> CanSignUpWithAsync(AsciiDomainName domain)
    {
        // A managed name has as many labels before its apex as the apex asks for; the apex itself has none
        var name = domain.DomainName;
        var fitsAnApex = _configuration.Registry.ManagedDomainApexes.Any(x =>
            name.EndsWith("." + x.Apex, StringComparison.OrdinalIgnoreCase) &&
            name[..^(x.Apex.Length + 1)].Split('.').Length == x.PrefixLabels.Count);
        return (fitsAnApex || !IsManagedDomain(name)) && await _registry.CanAddNewRegistration(name);
    }

    //

    public Task AssertSignupPassAsync(AsciiDomainName domain, string? signupPassId)
    {
        return _signupGuard.AssertValidAsync(signupPassId, domain);
    }

    //

    public async Task<bool> IsInvitationCodeNeeded()
    {
        return TakesInvitationCodes && await _signupGuard.IsCodeRequiredAsync();
    }

    //

    public Task<bool> IsValidInvitationCode(string code)
    {
        return CheckInvitationCodeAsync(code, askService: true);
    }

    //

    public Task<bool> IsInvitationCodeWorthUsing(string code)
    {
        return CheckInvitationCodeAsync(code, askService: false);
    }

    //

    public Task<bool> CodeGrantsPublicWebPresence(string code)
    {
        var withoutPresence = string.IsNullOrEmpty(code)
            ? _invitationCodes.IsEnabled
            : MatchesAny(_configuration.Registry.InvitationCodesWithoutPublicWebPresence, code);
        return Task.FromResult(!withoutPresence);
    }

    //

    // A configured code is accepted as is. A service code is only checked for its shape unless askService:
    // using it, which CreateIdentityOnDomainAsync does, is the real check.
    private async Task<bool> CheckInvitationCodeAsync(string input, bool askService)
    {
        if (!TakesInvitationCodes)
        {
            return true;
        }

        var code = NormalizeInvitationCode(input);
        if (code == null)
        {
            return !await _signupGuard.IsCodeRequiredAsync();
        }

        if (IsConfiguredInvitationCode(code))
        {
            return true;
        }

        if (!_invitationCodes.IsEnabled)
        {
            return false;
        }

        return askService
            ? await _invitationCodes.IsValidAsync(code)
            : InvitationCodeServiceClient.LooksLikeCode(code);
    }

    private bool TakesInvitationCodes =>
        _configuration.Registry.InvitationCodes.Count > 0 ||
        _configuration.Registry.InvitationCodesWithoutPublicWebPresence.Count > 0 ||
        _invitationCodes.IsEnabled;

    // Where a code enters: the same string is then matched against config, sent to the service and stored
    private static string? NormalizeInvitationCode(string? code) => string.IsNullOrWhiteSpace(code) ? null : code.Trim();

    private bool IsServiceCode(string code) => _invitationCodes.IsEnabled && !IsConfiguredInvitationCode(code);

    private bool IsConfiguredInvitationCode(string code)
    {
        return MatchesAny(_configuration.Registry.InvitationCodes, code) ||
               MatchesAny(_configuration.Registry.InvitationCodesWithoutPublicWebPresence, code);
    }

    private static bool MatchesAny(List<string> codes, string code)
    {
        return codes.Exists(c => string.Equals(c, code, StringComparison.InvariantCultureIgnoreCase));
    }
}
