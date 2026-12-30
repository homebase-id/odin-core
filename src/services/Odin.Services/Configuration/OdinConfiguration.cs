using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Odin.Core.Configuration;
using Odin.Core.Exceptions;
using Odin.Services.Registry;
using Odin.Core.Storage.Cache;
using Odin.Core.Storage.Factory;
using Odin.Core.Storage.ObjectStorage;
using Odin.Core.Util;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Email;
using Odin.Services.Registry.Registration;

namespace Odin.Services.Configuration;

#nullable enable

public class OdinConfiguration
{
    public HostSection Host { get; init; } = new();

    public RegistrySection Registry { get; init; } = new();

    public AccountRecoverySection AccountRecovery { get; init; } = new();

    public DevelopmentSection Development { get; init; } = new();

    public LoggingSection Logging { get; init; } = new();
    public BackgroundServicesSection BackgroundServices { get; init; } = new();
    public CertificateRenewalSection CertificateRenewal { get; init; } = new();

    public EmailSection Email { get; init; } = new();
    public AdminSection Admin { get; init; } = new();

    public FeedSection Feed { get; init; } = new();

    public PushNotificationSection PushNotification { get; init; } = new();
    public DatabaseSection Database { get; init; } = new();

    public RedisSection Redis { get; init; } = new();
    public CacheSection Cache { get; init; } = new();

    public S3StorageSection S3Storage { get; init; } = new();
    public S3PayloadSection S3Payload { get; init; } = new();
    public PayloadMoveSection PayloadMove { get; init; } = new();
    public HostingProviderSection HostingProvider { get; init; } = new();

    /// <summary>
    /// The provisioning domain is served (and needs its certificate) when this host provisions, and when it
    /// serves moved payloads, whose endpoint is on that domain.
    /// </summary>
    public bool ServesProvisioningDomain => Registry.ProvisioningEnabled || PayloadMove.SourceEnabled;

    public CdnSection Cdn { get; init; } = new();

    public OpenObserveSection OpenObserve { get; init; } = new();

    public StunSection Stun { get; init; } = new();

    public TurnSection Turn { get; init; } = new();

    public OdinConfiguration()
    {
        // Mockable support
    }

    //

    public OdinConfiguration(IConfiguration config)
    {
        Host = new HostSection(config);
        Logging = new LoggingSection(config);
        BackgroundServices = new BackgroundServicesSection(config);
        Registry = new RegistrySection(config);
        Email = new EmailSection(config);
        Admin = new AdminSection(config);
        AccountRecovery = new AccountRecoverySection(config);
        Development = new DevelopmentSection(config);
        Feed = new FeedSection(config);
        CertificateRenewal = new CertificateRenewalSection(config);
        PushNotification = new PushNotificationSection(config);
        Database = new DatabaseSection(config);
        Redis = new RedisSection(config);
        Cache = new CacheSection(config);
        S3Storage = new S3StorageSection(config);
        S3Payload = new S3PayloadSection(config);
        PayloadMove = new PayloadMoveSection(config);
        HostingProvider = new HostingProviderSection(config);
        Cdn = new CdnSection(config);
        OpenObserve = new OpenObserveSection(config);
        Stun = new StunSection(config);
        Turn = new TurnSection(config);
    }

    //

    public class FeedSection
    {
        public int MaxCommentsInPreview { get; init; }

        public FeedSection()
        {
            // Mockable support
        }

        public FeedSection(IConfiguration config)
        {
            MaxCommentsInPreview = config.GetOrDefault("Feed:MaxCommentsInPreview", 3);
        }
    }

    //

    public class AccountRecoverySection
    {
        public bool Enabled { get; init; }
        public Guid AutomatedIdentityKey { get; init; }

        /// <summary>
        /// The identities to use when users enable automated password recovery
        /// </summary>
        public List<string> AutomatedPasswordRecoveryIdentities { get; init; } = [];

        public AccountRecoverySection()
        {
            // Mockable support
        }

        public AccountRecoverySection(IConfiguration config)
        {
            Enabled = config.GetOrDefault("AccountRecovery:Enabled", false);
            if (Enabled)
            {
                AutomatedIdentityKey = config.Required<Guid>("AccountRecovery:AutomatedIdentityKey");
                AutomatedPasswordRecoveryIdentities = config.Required<List<string>>("AccountRecovery:AutomatedPasswordRecoveryIdentities");
            }
        }
    }

    /// <summary>
    /// Settings specific to the development/demo process
    /// </summary>
    public class DevelopmentSection
    {
        public bool Enabled { get; }
        public List<string> PreconfiguredDomains { get; init; } = [];
        public string SslSourcePath { get; init; } = "";
        public bool VersionUpgradeTestModeEnabled { get; init; }

        /// <summary>
        /// Shortens the recovery-key waiting period (14 days otherwise) so it can be exercised
        /// locally and in tests. Null leaves the production period.
        /// </summary>
        public int? RecoveryKeyWaitingPeriodSeconds { get; init; }

        /// <summary>
        /// Tests only: server-dealt Shamir locks the recovery phrase, as every deal did before recovery
        /// in the browser, until the phrase is taken over.  Lets a test recover with such a deal and
        /// take the phrase over from one.
        /// </summary>
        public bool DealsLockThePhrase { get; init; }

        public DevelopmentSection()
        {
            // Mockable support
        }

        public DevelopmentSection(IConfiguration config)
        {
            Enabled = config.SectionExists("Development");
            if (Enabled)
            {
                PreconfiguredDomains = config.GetOrDefault("Development:PreconfiguredDomains", PreconfiguredDomains).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                SslSourcePath = config.Required<string>("Development:SslSourcePath");
                VersionUpgradeTestModeEnabled = config.GetOrDefault("Development:VersionUpgradeTestModeEnabled", false);
                RecoveryKeyWaitingPeriodSeconds = config.GetOrDefault<int?>("Development:RecoveryKeyWaitingPeriodSeconds", null);
                DealsLockThePhrase = config.GetOrDefault("Development:DealsLockThePhrase", false);
            }
        }
    }

    //

    public class RegistrySection
    {
        /// <summary>
        /// Invitation codes that register an identity with a public web presence
        /// </summary>
        public List<string> InvitationCodes { get; init; } = [];

        /// <summary>
        /// Invitation codes that register an identity without a public web presence
        /// </summary>
        public List<string> InvitationCodesWithoutPublicWebPresence { get; init; } = [];

        /// <summary>
        /// The invitation-code service (#1908), homebase-id/raven-hosting. Off when empty. Must be https,
        /// except on loopback.
        /// </summary>
        public string InvitationCodeServiceUrl { get; init; } = "";

        /// <summary>
        /// The service's signup key. Homebase-run hosts only, never self-hosted ones.
        /// </summary>
        public string InvitationCodeServiceApiKey { get; init; } = "";

        public string PowerDnsHostAddress { get; init; } = "";
        public string PowerDnsApiKey { get; set; } = "";

        public string ProvisioningDomain { get; init; } = "";
        public bool ProvisioningEnabled { get; init; }

        public List<ManagedDomainApex> ManagedDomainApexes { get; init; } = [];

        /// <summary>
        /// The key the hosting company's account service (raven-hosting) sends to manage identities here: today
        /// reading and setting an identity's plan at /api/plans/v1 on the provisioning domain. Empty: that API is off.
        /// </summary>
        public string AccountServiceApiKey { get; init; } = "";

        /// <summary>
        /// Whether the post-startup DNS infrastructure check runs (<see cref="Odin.Services.Dns.Health.DnsInfraVerifier"/>).
        /// Default true; set false where the configured hostnames are not the real ones — a dev box
        /// resolves them through /etc/hosts, so every lookup fails and the retry loop just logs noise.
        /// Not a domain allowlist on purpose: the infra domain is also the production one, so
        /// skipping it by name would disable the check exactly where it is wanted.
        /// </summary>
        public bool DnsInfraVerificationEnabled { get; init; } = true;

        public DnsConfigurationSet DnsConfigurationSet { get; init; } = new("127.0.0.1", "example.com");
        public List<string> DnsResolvers { get; init; } = [];
        public long DaysUntilAccountDeletion { get; init; } = long.MaxValue;

        /// <summary>
        /// How often each node checks for a registry change it was never told about (see
        /// <see cref="Odin.Services.Registry.IIdentityRegistry.CatchUpAsync"/>). It bounds how long a
        /// node can keep serving an identity the others have paused, so an export waits at least this long.
        /// </summary>
        public int CatchUpIntervalSeconds { get; init; } = 30;

        public RegistrySection()
        {
            // Mockable support
        }

        public RegistrySection(IConfiguration config)
        {
            PowerDnsHostAddress = config.GetOrDefault("Registry:PowerDnsHostAddress", "localhost");
            PowerDnsApiKey = config.GetOrDefault("Registry:PowerDnsApiKey", "");
            ProvisioningDomain = config.Required<string>("Registry:ProvisioningDomain").Trim().ToLower();
            ProvisioningEnabled = config.GetOrDefault("Registry:ProvisioningEnabled", true);
            AsciiDomainNameValidator.AssertValidDomain(ProvisioningDomain);
            ManagedDomainApexes = config.GetOrDefault("Registry:ManagedDomainApexes", ManagedDomainApexes);
            DnsInfraVerificationEnabled = config.GetOrDefault("Registry:DnsInfraVerificationEnabled", true);
            DnsResolvers = config.GetOrDefault("Registry:DnsResolvers",
                new List<string> { "1.1.1.1", "8.8.8.8", "9.9.9.9", "208.67.222.222" });
            DnsConfigurationSet = new DnsConfigurationSet(
                config.Required<List<string>>("Registry:DnsRecordValues:ApexARecords")
                    .First(), // SEB:NOTE we currently only allow one A record
                config.Required<string>("Registry:DnsRecordValues:ApexAliasRecord"),
                // Deliberately no default nameservers: a deployment that runs its own PowerDNS
                // but doesn't configure NameServers must NOT instruct its users to delegate to
                // somebody else's infrastructure. NS delegation is opt-in via config.
                config.GetOrDefault("Registry:DnsRecordValues:NameServers", new List<string>()),
                config.GetOrDefault("Registry:DnsRecordValues:SoaAdminEmail", ""));
            InvitationCodes = config.GetOrDefault("Registry:InvitationCodes", InvitationCodes);
            InvitationCodesWithoutPublicWebPresence = config.GetOrDefault(
                "Registry:InvitationCodesWithoutPublicWebPresence", InvitationCodesWithoutPublicWebPresence);
            // Not Required: a host with the URL but no key runs with invitation codes off and logs why
            // (InvitationCodeServiceClient), rather than failing to start
            InvitationCodeServiceUrl = config.GetOrDefault("Registry:InvitationCodeService:Url", "").Trim().TrimEnd('/');
            InvitationCodeServiceApiKey = config.GetOrDefault("Registry:InvitationCodeService:ApiKey", "").Trim();
            DaysUntilAccountDeletion = config.GetOrDefault("Registry:DaysUntilAccountDeletion", 30);
            CatchUpIntervalSeconds = config.GetOrDefault("Registry:CatchUpIntervalSeconds", CatchUpIntervalSeconds);
            AccountServiceApiKey = config.GetOrDefault("Registry:AccountService:ApiKey", "").Trim();

            var ambiguousCodes = InvitationCodes
                .Intersect(InvitationCodesWithoutPublicWebPresence, StringComparer.InvariantCultureIgnoreCase)
                .ToList();
            if (ambiguousCodes.Count > 0)
            {
                throw new OdinSystemException(
                    "Registry:InvitationCodes and Registry:InvitationCodesWithoutPublicWebPresence must not overlap: " +
                    string.Join(", ", ambiguousCodes));
            }
        }

        public class ManagedDomainApex
        {
            public string Apex { get; init; } = "";
            public List<string> PrefixLabels { get; init; } = [];
        }
    }

    //

    public class HostSection
    {
        public string TenantDataRootPath { get; init; } = "";
        public string SystemDataRootPath { get; init; } = "";
        public string DataProtectionKeyPath { get; init; } = "";
        public bool Http1Only { get; init; }

        public int ClientRegistrationThreshold { get; init; }
        public int ClientRegistrationWindowThreshold { get; init; }

        /// <summary>
        /// List of IPv4 or IPv6 IP address on which to listen
        /// </summary>
        public List<ListenEntry> IpAddressListenList { get; } = [];

        public int ShutdownTimeoutSeconds { get; init; }
        public Guid SystemProcessApiKey { get; set; }

        public int IpRateLimitRequestsPerSecond { get; init; }
        /// <summary>Null = enabled in Production only (the historical behaviour).</summary>
        public bool? IpRateLimitEnabled { get; init; }

        public string ReportContentUrl { get; set; } = "";

        public int DefaultHttpPort => IpAddressListenList.FirstOrDefault()?.HttpPort ?? 80;
        public int DefaultHttpsPort => IpAddressListenList.FirstOrDefault()?.HttpsPort ?? 443;
        public int HomePageCachingExpirationSeconds { get; set; }
        public string PushNotificationSubject { get; set; } = "";

        /// <summary>
        /// Number of times to retry a file.move operation
        /// </summary>
        public int FileOperationRetryAttempts { get; init; }

        /// <summary>
        /// Number of milliseconds to delay between file.move attempts
        /// </summary>
        public TimeSpan FileOperationRetryDelayMs { get; init; }

        public int PeerOperationMaxAttempts { get; init; }
        public int OutboxOperationMaxAttempts { get; init; }

        /// <summary>
        /// How long an outbox item may keep being deferred while the recipient answers "retry later"
        /// (503/507 with a Retry-After header). Such a deferral does not count against
        /// <see cref="OutboxOperationMaxAttempts"/>, so this is what bounds it: measured from the time
        /// the item was added to the outbox. Long enough for a human to free up storage.
        /// </summary>
        public TimeSpan OutboxRetryLaterMaxAge { get; init; }

        /// <summary>
        /// How long this identity caches a peer drive's write-only public key (docs/drive-public-keys-plan.md).
        /// </summary>
        public TimeSpan PeerDriveKeyCacheAge { get; init; }

        public TimeSpan PeerOperationDelayMs { get; init; }

        /// <summary>
        /// The age in seconds of items that should be recovered which have been
        /// popped (checked out) of the inbox/outbox queue w/o having been marked complete or failed
        /// </summary>
        public int InboxOutboxRecoveryAgeSeconds { get; init; }

        public TimeSpan CapiSessionLifetime { get; init; }

        /// <summary>
        /// The largest payload this host stores, from its owner or a peer: one past it is refused as it streams in
        /// (<see cref="Registry.TenantQuotaGuard.LimitPayload"/>).  The quota alone asks only whether the identity is
        /// already full, so one payload could go over it by its whole size.
        /// </summary>
        public long MaxPayloadBytes { get; init; } = DefaultMaxPayloadBytes;

        public const long DefaultMaxPayloadBytes = 50L * 1000 * 1000 * 1000;

        public HostSection()
        {
            // Mockable support
        }

        public HostSection(IConfiguration config)
        {
            TenantDataRootPath = Env.ExpandEnvironmentVariablesCrossPlatform(config.Required<string>("Host:TenantDataRootPath"));

            SystemDataRootPath = Env.ExpandEnvironmentVariablesCrossPlatform(config.Required<string>("Host:SystemDataRootPath"));

            DataProtectionKeyPath = Path.Combine(SystemDataRootPath, "asp-data-protection-keys");

            Http1Only = config.GetOrDefault("Host:Http1Only", false);

            IpAddressListenList = config.Required<List<ListenEntry>>("Host:IPAddressListenList");
            foreach (var entry in IpAddressListenList.Where(e => e.ProxyProtocol.Enabled))
            {
                if (entry.ProxyProtocol.TrustedProxies.Count == 0)
                {
                    throw new OdinConfigException(
                        $"Host:IPAddressListenList entry {entry.Ip}:{entry.HttpsPort} enables ProxyProtocol without TrustedProxies");
                }

                try
                {
                    entry.ProxyProtocol.GetTrustedNetworks();
                }
                catch (FormatException e)
                {
                    throw new OdinConfigException(
                        $"Host:IPAddressListenList entry {entry.Ip}:{entry.HttpsPort} has an invalid ProxyProtocol:TrustedProxies value: {e.Message}");
                }
            }

            HomePageCachingExpirationSeconds = config.GetOrDefault("Host:HomePageCachingExpirationSeconds", 5 * 60);

            ShutdownTimeoutSeconds = config.GetOrDefault("Host:ShutdownTimeoutSeconds", 120);
            MaxPayloadBytes = config.GetOrDefault("Host:MaxPayloadBytes", DefaultMaxPayloadBytes);
            SystemProcessApiKey = config.GetOrDefault("Host:SystemProcessApiKey", Guid.NewGuid());

            PushNotificationSubject = config.GetOrDefault("Host:PushNotificationSubject", "mailto:info@homebase.id");
            FileOperationRetryAttempts = config.GetOrDefault("Host:FileOperationRetryAttempts", 8);
            FileOperationRetryDelayMs = TimeSpan.FromMilliseconds(config.GetOrDefault("Host:FileOperationRetryDelayMs", 100));

            PeerOperationMaxAttempts = config.GetOrDefault("Host:PeerOperationMaxAttempts", 3);
            PeerOperationDelayMs = TimeSpan.FromMilliseconds(config.GetOrDefault("Host:PeerOperationDelayMs", 300));

            OutboxOperationMaxAttempts = config.GetOrDefault("Host:OutboxOperationMaxAttempts", 30);

            OutboxRetryLaterMaxAge =
                TimeSpan.FromSeconds(config.GetOrDefault("Host:OutboxRetryLaterMaxAgeSeconds", 7 * 24 * 60 * 60));
            if (OutboxRetryLaterMaxAge <= TimeSpan.Zero)
            {
                throw new OdinConfigException("Invalid OutboxRetryLaterMaxAgeSeconds");
            }

            PeerDriveKeyCacheAge =
                TimeSpan.FromSeconds(config.GetOrDefault("Host:PeerDriveKeyCacheSeconds", 7 * 24 * 60 * 60));
            if (PeerDriveKeyCacheAge < FusionCacheWrapper.MinL2Duration)
            {
                throw new OdinConfigException($"PeerDriveKeyCacheSeconds must be at least {FusionCacheWrapper.MinL2Duration.TotalSeconds}");
            }

            ReportContentUrl = config.GetOrDefault<string>("Host:ReportContentUrl");

            InboxOutboxRecoveryAgeSeconds = config.GetOrDefault("Host:InboxOutboxRecoveryAgeSeconds", 24 * 60 * 60);

            // SEB:TODO figure out what the rate limit should default to. FE requests an insane amount of files in development mode.
            IpRateLimitRequestsPerSecond = config.GetOrDefault("Host:IpRateLimitRequestsPerSecond", 1000);
            IpRateLimitEnabled = bool.TryParse(config["Host:IpRateLimitEnabled"], out var rateLimitEnabled) ? rateLimitEnabled : null;

            ClientRegistrationThreshold = config.GetOrDefault("Host:ClientRegistrationThreshold", 10);
            ClientRegistrationWindowThreshold = config.GetOrDefault("Host:ClientRegistrationWindowThreshold", 3);

            CapiSessionLifetime = TimeSpan.FromMinutes(config.GetOrDefault("Host:CapiSessionLifetimeMinutes", 10));
            if (CapiSessionLifetime < TimeSpan.FromMinutes(1))
            {
                throw new OdinConfigException("Invalid CapiSessionLifetime");
            }
        }
    }

    public class ListenEntry
    {
        public string Ip { get; init; } = "";
        public int HttpsPort { get; init; } = 0;
        public int HttpPort { get; init; } = 0;
        public ProxyProtocolEntry ProxyProtocol { get; init; } = new();

        public IPAddress GetIp()
        {
            return this.Ip == "*" ? IPAddress.Any : IPAddress.Parse(this.Ip);
        }
    }

    //

    /// <summary>
    /// PROXY protocol (v1 or v2) on a listen entry, for running behind an L4 load balancer that
    /// cannot terminate TLS (per-tenant SNI certificates). When enabled, every connection on the
    /// entry's ports must start with a PROXY header AND come from one of <see cref="TrustedProxies"/>;
    /// anything else is closed. Health-check monitors on the balancer must send the header too.
    /// </summary>
    public class ProxyProtocolEntry
    {
        public bool Enabled { get; init; }
        public List<string> TrustedProxies { get; init; } = [];

        public IReadOnlyList<IPNetwork> GetTrustedNetworks()
        {
            return TrustedProxies.Select(ParseNetwork).ToList();
        }

        private static IPNetwork ParseNetwork(string value)
        {
            var text = value.Trim();
            if (!text.Contains('/'))
            {
                var address = IPAddress.Parse(text);
                text = $"{address}/{(address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)}";
            }

            return IPNetwork.Parse(text);
        }
    }

    //

    public class BackgroundServicesSection
    {
        public int EnsureCertificateProcessorIntervalSeconds { get; init; }
        public int InboxOutboxReconciliationIntervalSeconds { get; init; }
        public int JobCleanUpIntervalSeconds { get; init; }
        public bool SystemBackgroundServicesEnabled { get; set; }
        public bool TenantBackgroundServicesEnabled { get; set; }

        public BackgroundServicesSection()
        {
            // Mockable support
        }

        public BackgroundServicesSection(IConfiguration config)
        {
            EnsureCertificateProcessorIntervalSeconds =
                config.Required<int>("BackgroundServices:EnsureCertificateProcessorIntervalSeconds");
            InboxOutboxReconciliationIntervalSeconds =
                config.Required<int>("BackgroundServices:InboxOutboxReconciliationIntervalSeconds");
            JobCleanUpIntervalSeconds = config.Required<int>("BackgroundServices:JobCleanUpIntervalSeconds");
            SystemBackgroundServicesEnabled = config.GetOrDefault("BackgroundServices:SystemBackgroundServicesEnabled", true);
            TenantBackgroundServicesEnabled = config.GetOrDefault("BackgroundServices:TenantBackgroundServicesEnabled", true);
        }
    }

    //

    public class LoggingSection
    {
        public string LogFilePath { get; init; } = "";
        public bool EnableStatistics { get; init; }

        public LoggingSection()
        {
            // Mockable support
        }

        public LoggingSection(IConfiguration config)
        {
            LogFilePath = Env.ExpandEnvironmentVariablesCrossPlatform(config.GetOrDefault("Logging:LogFilePath", ""));
            EnableStatistics = config.GetOrDefault("Logging:EnableStatistics", false);
        }
    }

    //

    public class CertificateRenewalSection
    {
        public bool UseCertificateAuthorityProductionServers { get; init; }
        public string CertificateAuthorityAssociatedEmail { get; init; } = "";
        public byte[] StorageKey { get; init; } = [];

        public CertificateRenewalSection()
        {
            // Mockable support
        }

        public CertificateRenewalSection(IConfiguration config)
        {
            UseCertificateAuthorityProductionServers =
                config.Required<bool>("CertificateRenewal:UseCertificateAuthorityProductionServers");
            CertificateAuthorityAssociatedEmail = config.Required<string>("CertificateRenewal:CertificateAuthorityAssociatedEmail");
            StorageKey = Convert.FromHexString(config.Required<string>("CertificateRenewal:StorageKey"));
            if (StorageKey.Length != 32)
            {
                throw new OdinConfigException("CertificateRenewal:StorageKey must be a 32-byte hex string");
            }
        }
    }

    //

    /// <summary>
    /// Mail: the mailboxes this host serves for its identities (Stalwart), and SMTP2GO, which
    /// relays their outbound mail and sends this host's own (see <see cref="RelaySection.SystemFrom"/>).
    /// </summary>
    public class EmailSection
    {
        public TenantMailSection TenantMail { get; init; } = new();
        public StalwartSection Stalwart { get; init; } = new();
        public RelaySection Relay { get; init; } = new();

        /// <summary>
        /// AES key encrypting tenant DKIM private keys at rest (DkimStore) - the
        /// CertificateRenewal:StorageKey pattern, as a separate key by hygiene.
        /// Optional until email activation ships to an environment: empty means
        /// the DkimStore refuses to operate, nothing else is affected.
        /// </summary>
        public byte[] DkimStorageKey { get; init; } = [];

        public EmailSection()
        {
            // Mockable support
        }

        public EmailSection(IConfiguration config)
        {
            TenantMail = new TenantMailSection(config);

            var dkimStorageKeyHex = config.GetOrDefault("Email:DkimStorageKey", "");
            if (!string.IsNullOrEmpty(dkimStorageKeyHex))
            {
                DkimStorageKey = Convert.FromHexString(dkimStorageKeyHex);
                if (DkimStorageKey.Length != 32)
                {
                    throw new OdinConfigException("Email:DkimStorageKey must be a 32-byte hex string");
                }
            }

            Stalwart = new StalwartSection(config);
            Relay = new RelaySection(config);
        }
    }

    /// <summary>
    /// SMTP2GO. Outbound relay for TENANT mail: Stalwart receives, and this is how it sends,
    /// because a host that cannot open port 25 outbound has no other route. Also how the HOST
    /// sends its own mail (password recovery, security reports), over the same API, when
    /// <see cref="SystemFrom"/> is set.
    ///
    /// Ships as <see cref="RelayProvider.None"/>: no onboarding, no extra DNS, no status rows,
    /// and no mail of the host's own.
    /// </summary>
    public class RelaySection
    {
        public RelayProvider Provider { get; init; } = RelayProvider.None;

        /// <summary>
        /// API key. Tenant onboarding needs the four /domain/* permissions; the host's own mail
        /// (<see cref="SystemFrom"/>) also needs /email/send.
        /// </summary>
        public string ApiKey { get; init; } = "";

        /// <summary>Regional endpoints exist (us-api, eu-api); one key works against all of them.</summary>
        public string ApiBaseUrl { get; init; } = "https://api.smtp2go.com/v3";

        /// <summary>What Stalwart smarthosts to. ACCOUNT-level credentials, deliberately:
        /// per-domain credentials are exactly why Mailgun could not relay for many tenants.</summary>
        public string SmtpHost { get; init; } = "";
        public int SmtpPort { get; init; } = 587;
        public string SmtpUsername { get; init; } = "";
        public string SmtpPassword { get; init; } = "";

        /// <summary>
        /// Link/open tracking. Off by default: it adds a third per-tenant CNAME and rewrites
        /// recipients' links, which sits badly with an end-to-end encrypted mail product.
        /// </summary>
        public bool EnableTracking { get; init; }

        /// <summary>
        /// Who the host's own mail comes from (Email:Relay:SystemFromEmail, SystemFromName).
        /// SMTP2GO refuses a sender whose domain it has not verified, so the domain must be a
        /// verified Sender Domain on the account. Unset means the host sends no mail of its own.
        /// </summary>
        public NameAndEmailAddress SystemFrom { get; init; } = new();

        public bool IsConfigured => Provider != RelayProvider.None;

        /// <summary>The host sends its own mail: recovery links, risk reports, provisioning.</summary>
        public bool SendsSystemMail => IsConfigured && !string.IsNullOrEmpty(SystemFrom.Email);

        public RelaySection()
        {
            // Mockable support
        }

        public RelaySection(IConfiguration config)
        {
            Provider = Enum.TryParse<RelayProvider>(
                config.GetOrDefault("Email:Relay:Provider", nameof(RelayProvider.None)),
                ignoreCase: true,
                out var provider)
                ? provider
                : throw new OdinConfigException(
                    "Email:Relay:Provider must be one of: " +
                    string.Join(", ", Enum.GetNames<RelayProvider>()));

            if (!IsConfigured)
            {
                return;
            }

            // Required once a provider is named, so a half-configured host fails at boot rather
            // than at the first tenant activation - by which point a mailbox exists that cannot
            // send, which is worse than not starting.
            ApiKey = config.Required<string>("Email:Relay:ApiKey");
            ApiBaseUrl = config.GetOrDefault("Email:Relay:ApiBaseUrl", "https://api.smtp2go.com/v3").TrimEnd('/');
            SmtpHost = config.Required<string>("Email:Relay:SmtpHost");
            SmtpPort = config.GetOrDefault("Email:Relay:SmtpPort", 587);
            SmtpUsername = config.Required<string>("Email:Relay:SmtpUsername");
            SmtpPassword = config.Required<string>("Email:Relay:SmtpPassword");
            EnableTracking = config.GetOrDefault("Email:Relay:EnableTracking", false);

            // Optional: a relay host without it still starts, and sends no mail of its own
            SystemFrom = new NameAndEmailAddress
            {
                Email = config.GetOrDefault("Email:Relay:SystemFromEmail", ""),
                Name = config.GetOrDefault("Email:Relay:SystemFromName", ""),
            };
        }
    }

    public enum RelayProvider
    {
        /// <summary>No outbound relay. Tenant mail is delivered by Stalwart directly, if it can.</summary>
        None,
        Smtp2Go,
    }


    public class StalwartSection
    {
        /// <summary>Management base URL, e.g. "http://localhost:9080" - the /jmap endpoint lives under it.</summary>
        public string BaseUrl { get; init; } = "";

        public string AdminUsername { get; init; } = "";
        public string AdminPassword { get; init; } = "";

        public bool IsConfigured => !string.IsNullOrEmpty(BaseUrl);

        public StalwartSection()
        {
            // Mockable support
        }

        public StalwartSection(IConfiguration config)
        {
            BaseUrl = config.GetOrDefault("Email:Stalwart:BaseUrl", "").TrimEnd('/');
            if (IsConfigured)
            {
                AdminUsername = config.Required<string>("Email:Stalwart:AdminUsername");
                AdminPassword = config.Required<string>("Email:Stalwart:AdminPassword");
            }
        }
    }

    public class TenantMailSection
    {
        public bool Enabled { get; init; }
        public string CanaryDomain { get; init; } = "";
        public List<string> MxNodes { get; init; } = [];
        public string SpfIncludeTarget { get; init; } = "";
        public string DmarcReportEmail { get; init; } = "";
        public string TlsReportEmail { get; init; } = "";

        /// <summary>
        /// The MTA-STS policy's mode (RFC 8461): "testing" (receivers report failures but still deliver),
        /// "enforce" or "none". Switch a fleet to "enforce" only once every node in <see cref="MxNodes"/>
        /// serves a certificate valid for its hostname, or enforcing senders stop delivering.
        /// </summary>
        public string MtaStsMode { get; init; } = DefaultMtaStsMode;

        /// <summary>How long receivers may cache the MTA-STS policy, in seconds (RFC 8461: at most 31557600)</summary>
        public int MtaStsMaxAgeSeconds { get; init; } = DefaultMtaStsMaxAgeSeconds;

        private const string DefaultMtaStsMode = "testing";
        private const int DefaultMtaStsMaxAgeSeconds = 86400;
        private const int MaxMtaStsMaxAgeSeconds = 31557600;
        private static readonly string[] MtaStsModes = ["testing", "enforce", "none"];

        public TenantMailSection()
        {
            // Mockable support
        }

        public TenantMailSection(IConfiguration config)
        {
            Enabled = config.GetOrDefault("Email:TenantMail:Enabled", false);
            if (Enabled)
            {
                CanaryDomain = config.GetOrDefault("Email:TenantMail:CanaryDomain", "");
                MxNodes = config.Required<List<string>>("Email:TenantMail:MxNodes");
                SpfIncludeTarget = config.Required<string>("Email:TenantMail:SpfIncludeTarget");
                DmarcReportEmail = config.Required<string>("Email:TenantMail:DmarcReportEmail");
                TlsReportEmail = config.Required<string>("Email:TenantMail:TlsReportEmail");

                // Blank, as an env var left empty to clear it, is unset
                var mode = config.GetOrDefault("Email:TenantMail:MtaStsMode", "");
                MtaStsMode = string.IsNullOrWhiteSpace(mode) ? DefaultMtaStsMode : mode;
                if (!MtaStsModes.Contains(MtaStsMode))
                {
                    throw new OdinConfigException(
                        $"Email:TenantMail:MtaStsMode '{MtaStsMode}' is not one of {string.Join(", ", MtaStsModes)}");
                }

                MtaStsMaxAgeSeconds = config.GetOrDefault("Email:TenantMail:MtaStsMaxAgeSeconds", DefaultMtaStsMaxAgeSeconds);
                if (MtaStsMaxAgeSeconds is <= 0 or > MaxMtaStsMaxAgeSeconds)
                {
                    throw new OdinConfigException(
                        $"Email:TenantMail:MtaStsMaxAgeSeconds {MtaStsMaxAgeSeconds} is not between 1 and {MaxMtaStsMaxAgeSeconds}");
                }
            }
        }
    }

    //

    public class AdminSection
    {
        public bool ApiEnabled { get; init; }
        public string ApiKey { get; init; } = "";
        public string ApiKeyHttpHeaderName { get; init; } = "";
        public int ApiPort { get; init; }

        /// <summary>
        /// Interface the admin API listens on. Defaults to "0.0.0.0", which is what this
        /// listener has always done - the address used to be hardcoded, so a deployment that
        /// wanted the admin API off the public interface had no way to ask for it and had to
        /// rely on a firewall rule instead. Set "127.0.0.1" to make it unreachable by
        /// construction rather than by filter.
        ///
        /// The default is deliberately NOT loopback: `Odin.Cli` is documented to talk to this
        /// port over the network (`-I admin.example.com:4444`), so changing the default would
        /// silently break existing remote administration. Deployments that do not need that
        /// should set it explicitly.
        /// </summary>
        public string ApiBindAddress { get; init; } = "0.0.0.0";

        public string Domain { get; init; } = "";
        public string ExportTargetPath { get; init; } = "";

        public AdminSection()
        {
            // Mockable support
        }

        public AdminSection(IConfiguration config)
        {
            ApiEnabled = config.GetOrDefault("Admin:ApiEnabled", false);
            if (ApiEnabled)
            {
                ApiKey = config.Required<string>("Admin:ApiKey");
                ApiKeyHttpHeaderName = config.Required<string>("Admin:ApiKeyHttpHeaderName");
                ApiPort = config.Required<int>("Admin:ApiPort");
                ApiBindAddress = config.GetOrDefault("Admin:ApiBindAddress", "0.0.0.0");
                if (!IPAddress.TryParse(ApiBindAddress, out _))
                {
                    throw new OdinConfigException(
                        $"Admin:ApiBindAddress '{ApiBindAddress}' is not a valid IP address");
                }
                Domain = config.Required<string>("Admin:Domain");
                ExportTargetPath = config.Required<string>("Admin:ExportTargetPath");
            }
        }
    }

    //

    /// <summary>
    /// The STUN Binding responder (issue #1838): a UDP listener that tells a WebRTC client which
    /// public IP:port its media socket appears from. Open and unauthenticated by protocol design;
    /// <see cref="Enabled"/> is the kill switch. See docs/stun.md.
    /// </summary>
    public class StunSection
    {
        public const int DefaultPort = 3478;

        /// <summary>On by default: the issue decided "open, with a kill switch".</summary>
        public bool Enabled { get; init; } = true;

        /// <summary>UDP port. 0 asks the OS for an ephemeral port (tests only).</summary>
        public int Port { get; init; } = DefaultPort;

        /// <summary>
        /// "*" binds dual-stack on every interface (IPv6 any with IPv4 mapped in, or IPv4 any where
        /// the OS has no IPv6). Unlike <see cref="ListenEntry.GetIp"/>, "*" here is not IPv4-only:
        /// ICE gathers both families and the reply must carry the family the request arrived on.
        /// </summary>
        public string BindAddress { get; init; } = "*";

        /// <summary>
        /// The stun: URLs this host's devices should use, sent in every app socket handshake. Empty
        /// means <c>stun:&lt;identity-domain&gt;:&lt;Port&gt;</c>, the right value for a single host; a
        /// cluster behind a load balancer lists its cores' own names (docs/stun.md). Environment
        /// form: <c>Stun__PublicUrls__0=stun:stun1-1.eu.example:3478</c>.
        /// </summary>
        public IReadOnlyList<string> PublicUrls { get; init; } = [];

        public StunSection()
        {
            // Mockable support
        }

        public StunSection(IConfiguration config)
        {
            // Validated whether or not the responder on this host is enabled: the list may name
            // other hosts, and a malformed entry would reach every client.
            PublicUrls = config.GetOrDefault("Stun:PublicUrls", new List<string>())
                .Where(url => !string.IsNullOrWhiteSpace(url))
                .ToList();
            foreach (var url in PublicUrls)
            {
                if (!IsStunUrl(url))
                {
                    throw new OdinConfigException($"Stun:PublicUrls entry '{url}' is not a stun: or stuns: URL with a valid host and port");
                }
            }

            Enabled = config.GetOrDefault("Stun:Enabled", true);
            if (Enabled)
            {
                Port = config.GetOrDefault("Stun:Port", DefaultPort);
                if (Port is < 0 or > 65535)
                {
                    throw new OdinConfigException($"Stun:Port '{Port}' is not a valid UDP port");
                }

                BindAddress = config.GetOrDefault("Stun:BindAddress", "*");
                if (BindAddress != "*" && !IPAddress.TryParse(BindAddress, out _))
                {
                    throw new OdinConfigException(
                        $"Stun:BindAddress '{BindAddress}' is not '*' or a valid IP address");
                }
            }
        }

        // RFC 7064: "stun:" or "stuns:" then host[:port], no "//", which is why System.Uri sees no
        // host in it.
        private static bool IsStunUrl(string url) => IsIceHostAndPort(AfterIceScheme(url, "stun"));

        /// <summary>
        /// What a client of <paramref name="tenantDomain"/> puts into its ICE servers: the configured
        /// list when there is one, regardless of <see cref="Enabled"/> (it names whoever answers);
        /// otherwise this host under the identity's own name; otherwise nothing, and the client
        /// gathers host candidates only.
        /// </summary>
        public IReadOnlyList<string> ClientUrls(string tenantDomain)
        {
            if (PublicUrls.Count > 0)
            {
                return PublicUrls;
            }

            return Enabled ? [$"stun:{tenantDomain}:{Port}"] : [];
        }

        public IPAddress GetBindAddress()
        {
            if (BindAddress == "*")
            {
                return Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any;
            }
            return IPAddress.Parse(BindAddress);
        }
    }

    // What follows "<scheme>:" or "<scheme>s:" (stun/stuns, turn/turns); null for any other scheme
    private static string? AfterIceScheme(string url, string scheme)
    {
        if (url.StartsWith(scheme + "s:", StringComparison.Ordinal))
        {
            return url[(scheme.Length + 2)..];
        }

        return url.StartsWith(scheme + ":", StringComparison.Ordinal) ? url[(scheme.Length + 1)..] : null;
    }

    // The host[:port] after an ICE server URL's scheme (RFC 7064 stun:, RFC 7065 turn:). The host is a
    // domain name (same rule as every other domain in config) or an IP literal; the port is 1-65535.
    private static bool IsIceHostAndPort(string? rest)
    {
        if (string.IsNullOrEmpty(rest))
        {
            return false;
        }

        string host;
        string? port = null;
        if (rest.StartsWith('['))
        {
            var close = rest.IndexOf(']');
            if (close < 0)
            {
                return false;
            }
            host = rest[1..close];
            var tail = rest[(close + 1)..];
            if (tail.Length > 0)
            {
                if (!tail.StartsWith(':'))
                {
                    return false;
                }
                port = tail[1..];
            }
            if (!IPAddress.TryParse(host, out var v6) || v6.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return false;
            }
        }
        else
        {
            var colon = rest.IndexOf(':');
            host = colon < 0 ? rest : rest[..colon];
            port = colon < 0 ? null : rest[(colon + 1)..];
            // An IPv4 literal must be written out in full ("1" parses as 0.0.0.1), or a domain.
            var isIPv4Literal = IPAddress.TryParse(host, out var v4) && v4.ToString() == host;
            if (!isIPv4Literal && !AsciiDomainNameValidator.TryValidateDomain(host))
            {
                return false;
            }
        }

        return port == null || (int.TryParse(port, out var p) && p is >= 1 and <= 65535);
    }

    //

    /// <summary>
    /// TURN relay logins (issue #1954). odin-core runs no TURN server: a coturn next to it relays, and
    /// odin-core hands devices short-lived logins signed with a secret only the two of them hold
    /// (TURN REST scheme, coturn's <c>use-auth-secret</c>). Off by default: a relay costs bandwidth and
    /// needs the secret. See docs/turn.md.
    /// </summary>
    public class TurnSection
    {
        public const int DefaultPort = 3479; // 3478/udp is the STUN responder's
        public const int DefaultCredentialLifetimeSeconds = 300;
        public const int MinSharedSecretLength = 32;

        public bool Enabled { get; init; }

        /// <summary>
        /// The turn: URLs devices get. Empty means this host under the identity's own name on
        /// <see cref="DefaultPort"/>, UDP and TCP; a cluster behind a load balancer lists its cores'
        /// own names, like <see cref="StunSection.PublicUrls"/>. Environment form:
        /// <c>Turn__Urls__0=turn:turn1-1.eu.example:3479?transport=udp</c>.
        /// </summary>
        public IReadOnlyList<string> Urls { get; init; } = [];

        /// <summary>
        /// The secret this host and its TURN server share, and nobody else: the same value goes into
        /// coturn's <c>static-auth-secret</c>. Never sent to a client. Environment form:
        /// <c>Turn__SharedSecret=…</c>.
        /// </summary>
        public string SharedSecret { get; init; } = "";

        /// <summary>
        /// How long a login can open a relay. The TURN server checks it only when a session starts,
        /// so a call outlives it; it bounds what a leaked login can do.
        /// </summary>
        public int CredentialLifetimeSeconds { get; init; } = DefaultCredentialLifetimeSeconds;

        public TurnSection()
        {
            // Mockable support
        }

        public TurnSection(IConfiguration config)
        {
            Enabled = config.GetOrDefault("Turn:Enabled", false);
            if (!Enabled)
            {
                return;
            }

            Urls = config.GetOrDefault("Turn:Urls", new List<string>())
                .Where(url => !string.IsNullOrWhiteSpace(url))
                .ToList();
            foreach (var url in Urls)
            {
                if (!IsTurnUrl(url))
                {
                    throw new OdinConfigException(
                        $"Turn:Urls entry '{url}' is not a turn: or turns: URL with a valid host, port and transport");
                }
            }

            SharedSecret = config.GetOrDefault("Turn:SharedSecret", "");
            if (SharedSecret.Length < MinSharedSecretLength)
            {
                throw new OdinConfigException(
                    $"Turn:SharedSecret must be at least {MinSharedSecretLength} characters when Turn:Enabled is true");
            }

            CredentialLifetimeSeconds = config.GetOrDefault("Turn:CredentialLifetimeSeconds", DefaultCredentialLifetimeSeconds);
            if (CredentialLifetimeSeconds is < 60 or > 86400)
            {
                throw new OdinConfigException(
                    $"Turn:CredentialLifetimeSeconds '{CredentialLifetimeSeconds}' is not between 60 and 86400");
            }
        }

        // RFC 7065: "turn:" or "turns:", host[:port], optionally "?transport=udp|tcp"
        private static bool IsTurnUrl(string url)
        {
            var rest = AfterIceScheme(url, "turn");
            var query = rest?.IndexOf('?') ?? -1;
            if (query >= 0)
            {
                if (rest![query..] is not ("?transport=udp" or "?transport=tcp"))
                {
                    return false;
                }
                rest = rest[..query];
            }

            return IsIceHostAndPort(rest);
        }

        /// <summary>The turn: URLs a device of <paramref name="tenantDomain"/> gets.</summary>
        public IReadOnlyList<string> ClientUrls(string tenantDomain)
        {
            if (Urls.Count > 0)
            {
                return Urls;
            }

            return
            [
                $"turn:{tenantDomain}:{DefaultPort}?transport=udp",
                $"turn:{tenantDomain}:{DefaultPort}?transport=tcp"
            ];
        }
    }

    //

    public class PushNotificationSection
    {
        public string BaseUrl { get; init; } = "";

        public PushNotificationSection()
        {
            // Mockable support
        }

        public PushNotificationSection(IConfiguration config)
        {
            BaseUrl = config.GetOrDefault("PushNotification:BaseUrl", "https://push.homebase.id");
        }
    }

    //

    public class DatabaseSection
    {
        public DatabaseType Type { get; init; }
        public string ConnectionString { get; init; } = "";

        public DatabaseSection()
        {
            // Mockable support
        }

        public DatabaseSection(IConfiguration config)
        {
            Type = config.GetOrDefault("Database:Type", DatabaseType.Sqlite);
            if (Type != DatabaseType.Sqlite) // Sqlite doesn't require a connection string
            {
                ConnectionString = config.Required<string>("Database:ConnectionString");
            }
        }
    }

    //

    public class RedisSection
    {
        public bool Enabled { get; init; }
        public string Configuration { get; init; } = "";

        public RedisSection()
        {
            // Mockable support
        }

        public RedisSection(IConfiguration config)
        {
            Enabled = config.GetOrDefault("Redis:Enabled", false);
            if (Enabled)
            {
                Configuration = config.Required<string>("Redis:Configuration");
            }
        }
    }

    //

    public class CacheSection
    {
        public long MemoryCacheSizeLimit { get; init; }
        public double MemoryCacheCompactionPercentage { get; init; }
        public Level2CacheType Level2CacheType { get; init; }

        public CacheSection()
        {
            // Mockable support
        }

        public CacheSection(IConfiguration config)
        {
            var guesstimatedMemoryCacheSizeLimit = EntrySize.GuesstimateMemoryCacheSizeLimit();
            MemoryCacheSizeLimit = config.GetOrDefault("Cache:MemoryCacheSizeLimit", guesstimatedMemoryCacheSizeLimit);
            MemoryCacheCompactionPercentage = config.GetOrDefault("Cache:MemoryCacheCompactionPercentage", 0.25);
            Level2CacheType = config.GetOrDefault("Cache:Level2CacheType", Level2CacheType.None);
        }
    }

    //

    public class S3StorageSection
    {
        public bool Enabled { get; init; }
        public string AccessKey { get; init; } = "";
        public string SecretAccessKey { get; init; } = "";
        public string ServiceUrl { get; init; } = "";
        public string Region { get; init; } = "";
        public bool ForcePathStyle { get; init; }
        public int RetryAttempts { get; init; } = 5;
        public int RetryInitialBackoffMs { get; init; } = 5000;
        public long CopyPartSizeBytes { get; init; } = S3AwsStorage.DefaultCopyPartSizeBytes;
        public long MultipartCopyThresholdBytes { get; init; } = S3AwsStorage.DefaultMultipartCopyThresholdBytes;

        public S3StorageSection()
        {
            // Mockable support
        }

        public S3StorageSection(IConfiguration config)
        {
            Enabled = config.GetOrDefault("S3Storage:Enabled", false);
            if (Enabled)
            {
                AccessKey = config.Required<string>("S3Storage:AccessKey");
                SecretAccessKey = config.Required<string>("S3Storage:SecretAccessKey");
                ServiceUrl = config.Required<string>("S3Storage:ServiceUrl");
                Region = config.GetOrDefault("S3Storage:Region", "");
                ForcePathStyle = config.GetOrDefault("S3Storage:ForcePathStyle", false);
                RetryAttempts = config.GetOrDefault("S3Storage:RetryAttempts", 5);
                RetryInitialBackoffMs = config.GetOrDefault("S3Storage:RetryInitialBackoffMs", 5000);
                CopyPartSizeBytes = config.GetOrDefault("S3Storage:CopyPartSizeBytes", S3AwsStorage.DefaultCopyPartSizeBytes);
                MultipartCopyThresholdBytes = config.GetOrDefault("S3Storage:MultipartCopyThresholdBytes",
                    S3AwsStorage.DefaultMultipartCopyThresholdBytes);
            }
        }
    }

    //

    /// <summary>
    /// Who runs this host for its owners, and what they give them (docs/hosting-plans.md). An identity's plan, quota
    /// and public web presence are on its registration; the plans themselves belong to the hosting provider.
    /// </summary>
    public class HostingProviderSection
    {
        public const long SixtyGigabytes = 60L * 1024 * 1024 * 1024;

        /// <summary>
        /// The provider's name, shown to owners ("We'll send you to ... to upgrade your plan"). Empty: no hosting
        /// provider, and owners are told to contact whoever runs the server.
        /// </summary>
        public string DisplayName { get; init; } = "";

        /// <summary>
        /// The provider's page for a bigger plan. An owner's browser is sent there with ?id=&lt;identity&gt;&amp;host=,
        /// and the page signs them in with YouAuth. Empty: none.
        /// </summary>
        public string UpgradeUrl { get; init; } = "";

        /// <summary>
        /// The provider's own domains: a YouAuth domain sign-in from one of these needs no consent screen. Exact,
        /// lower-case names, no wildcards; never apps.
        /// </summary>
        public IReadOnlySet<string> AutoConsentDomains { get; init; } = new HashSet<string>();

        /// <summary>
        /// The quota of an identity that has none on its registration: every identity from before quotas were
        /// stored there. There is no unlimited.
        /// </summary>
        public long DefaultQuotaBytes { get; init; } = SixtyGigabytes;

        /// <summary>
        /// Whether an identity that has nothing about email on its registration may have it
        /// </summary>
        public bool DefaultEmailEnabled { get; init; }

        /// <summary>
        /// The email aliases of an identity that has no limit on its registration
        /// </summary>
        public int DefaultEmailAliasLimit { get; init; }

        public HostingProviderSection()
        {
            // Mockable support
        }

        public HostingProviderSection(IConfiguration config)
        {
            DisplayName = config.GetOrDefault("HostingProvider:DisplayName", "").Trim();
            UpgradeUrl = config.GetOrDefault("HostingProvider:UpgradeUrl", "").Trim();
            // Validated and lower-cased as every YouAuth domain is (AsciiDomainName), so a sign-in compares like for like
            AutoConsentDomains = config.GetOrDefault("HostingProvider:AutoConsentDomains", new List<string>())
                .Where(d => d.Trim() != "")
                .Select(d => new AsciiDomainName(d.Trim()).DomainName)
                .ToHashSet();
            DefaultQuotaBytes = config.GetOrDefault("HostingProvider:DefaultQuotaBytes", SixtyGigabytes);
            DefaultEmailEnabled = config.GetOrDefault("HostingProvider:DefaultEmailEnabled", false);
            DefaultEmailAliasLimit = config.GetOrDefault("HostingProvider:DefaultEmailAliasLimit", 0);

            AssertValidUpgradeUrl(UpgradeUrl);
            if (DefaultQuotaBytes <= 0)
            {
                throw new OdinSystemException($"HostingProvider:DefaultQuotaBytes must be more than 0: {DefaultQuotaBytes}");
            }
            if (DefaultEmailAliasLimit < 0)
            {
                throw new OdinSystemException($"HostingProvider:DefaultEmailAliasLimit must not be negative: {DefaultEmailAliasLimit}");
            }
        }

        /// <summary>
        /// The quota of an identity: its own, or the default when it has none
        /// </summary>
        public long QuotaFor(long? quotaBytes) => quotaBytes ?? DefaultQuotaBytes;

        /// <summary>
        /// Whether an identity may have email: its own value, or the default when it has none
        /// </summary>
        public bool EmailEnabledFor(bool? emailEnabled) => emailEnabled ?? DefaultEmailEnabled;

        /// <summary>
        /// The email aliases an identity may have: its own limit, or the default when it has none
        /// </summary>
        public int EmailAliasLimitFor(int? emailAliasLimit) => emailAliasLimit ?? DefaultEmailAliasLimit;

        /// <summary>
        /// The upgrade page for this identity: <see cref="UpgradeUrl"/> with ?id=&lt;identity&gt;&amp;host=&lt;this
        /// host's provisioning domain&gt; added. Null when there is none. Both are hints anyone can edit: the page
        /// takes the identity from YouAuth, and uses host only to pick one of the hosts it already knows.
        /// </summary>
        /// <summary>
        /// What an owner is told about the hosting provider: null when there is none (no display name)
        /// </summary>
        public HostingProviderInfo? InfoFor(string identity, string provisioningDomain) =>
            DisplayName == "" ? null : new HostingProviderInfo(DisplayName, UpgradeUrlFor(identity, provisioningDomain));

        public string? UpgradeUrlFor(string identity, string provisioningDomain)
        {
            if (UpgradeUrl == "")
            {
                return null;
            }

            var separator = UpgradeUrl.Contains('?') ? "&" : "?";
            return $"{UpgradeUrl}{separator}id={Uri.EscapeDataString(identity)}&host={Uri.EscapeDataString(provisioningDomain)}";
        }

        // An owner's browser is sent there, so only an absolute https address; a fragment would swallow the ?id=
        private static void AssertValidUpgradeUrl(string upgradeUrl)
        {
            if (upgradeUrl == "")
            {
                return;
            }

            if (!Uri.TryCreate(upgradeUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Fragment != "")
            {
                throw new OdinSystemException(
                    $"HostingProvider:UpgradeUrl must be an absolute https address without a #fragment: '{upgradeUrl}'");
            }
        }
    }

    /// <summary>
    /// Moving an identity's payloads to another host: this host serving them as the source, and pulling
    /// them as the target. See docs/superpowers/specs/2026-08-31-payload-migration-design.md.
    /// </summary>
    public class PayloadMoveSection
    {
        /// <summary>
        /// Serve the payloads of identities exported from this host, on the provisioning domain, to the
        /// host that imported them. Export refuses while this is off.
        /// </summary>
        public bool SourceEnabled { get; init; }

        /// <summary>
        /// How many payloads the target transfers at once.
        /// </summary>
        public int Parallelism { get; init; } = 5;

        public PayloadMoveSection()
        {
            // Mockable support
        }

        public PayloadMoveSection(IConfiguration config)
        {
            SourceEnabled = config.GetOrDefault("PayloadMove:SourceEnabled", false);
            Parallelism = Math.Max(1, config.GetOrDefault("PayloadMove:Parallelism", Parallelism));
        }
    }

    public class S3PayloadSection
    {
        public bool Enabled { get; init; }
        public string BucketName { get; init; } = "";
        public string RootPath { get; init; } = "";

        public S3PayloadSection()
        {
            // Mockable support
        }

        public S3PayloadSection(IConfiguration config)
        {
            Enabled = config.GetOrDefault("S3Payload:Enabled", false);
            if (Enabled)
            {
                if (!config.GetOrDefault("S3Storage:Enabled", false))
                {
                    throw new OdinConfigException("S3Storage must be enabled if S3Payload is enabled");
                }
                BucketName = config.Required<string>("S3Payload:BucketName");
                RootPath = config.GetOrDefault("S3Payload:RootPath", "payloads");
            }
        }
    }

    //

    public class CdnSection
    {
        public bool Enabled { get; set; }
        public string PayloadBaseUrl { get; init; } = "";

        public ClientAuthenticationToken ExpectedAuthToken { get; init; } = new();

        public CdnSection()
        {
            // Mockable support
        }

        public CdnSection(IConfiguration config)
        {
            Enabled = config.GetOrDefault("Cdn:Enabled", false);
            if (Enabled)
            {
                PayloadBaseUrl = config.Required<string>("Cdn:PayloadBaseUrl").Trim();
                if (!PayloadBaseUrl.StartsWith("http://") && !PayloadBaseUrl.StartsWith("https://"))
                {
                    throw new OdinConfigException("Cdn:PayloadBaseUrl must begin with http:// or https://");
                }

                if (PayloadBaseUrl.EndsWith('/'))
                {
                    throw new OdinConfigException("Cdn:PayloadBaseUrl must not end with a trailing slash '/'");
                }

                var value = config.Required<string>("Cdn:RequiredAuthToken");
                if (!ClientAuthenticationToken.TryParse(value, out var requiredAuthToken))
                {
                    throw new OdinConfigException("Missing required auth token config.");
                }

                ExpectedAuthToken = requiredAuthToken;
            }
        }
    }

    //

    public class OpenObserveSection
    {
        public bool Enabled { get; init; }
        public string Endpoint { get; init; } = "";
        public string Username { get; init; } = "";
        public string Password { get; init; } = "";
        public string ServiceName { get; init; } = "";

        public OpenObserveSection()
        {
            // Mockable support
        }

        public OpenObserveSection(IConfiguration config)
        {
            Enabled = config.GetOrDefault("OpenObserve:Enabled", false);
            if (Enabled)
            {
                Endpoint = config.Required<string>("OpenObserve:Endpoint");
                Username = config.Required<string>("OpenObserve:Username");
                Password = config.Required<string>("OpenObserve:Password");
                ServiceName = config.Required<string>("OpenObserve:ServiceName");
            }
        }
    }


}