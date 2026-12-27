using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Autofac;
using DnsClient;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Odin.Core.Dns;
using Odin.Core.Exceptions;
using Odin.Core.Http;
using Odin.Core.Logging;
using Odin.Core.Logging.Memory;
using Odin.Core.Serialization;
using Odin.Core.Storage.Cache;
using Odin.Core.Storage.Concurrency;
using Odin.Core.Storage.Database;
using Odin.Core.Storage.Database.System;
using Odin.Core.Storage.Factory;
using Odin.Core.Storage.ObjectStorage;
using Odin.Core.Storage.PubSub;
using Odin.Core.Tasks;
using Odin.Hosting.Authentication.Owner;
using Odin.Hosting.Authentication.Peer;
using Odin.Hosting.Authentication.System;
using Odin.Hosting.Authentication.YouAuth;
using Odin.Hosting.Controllers.Admin;
using Odin.Hosting.Controllers.PayloadMove;
using Odin.Hosting.Controllers.PlanService;
using Odin.Hosting.Controllers.Registration;
using Odin.Hosting.Extensions;
using Odin.Hosting.Multitenant;
using Odin.Hosting.UnifiedV2.Authentication;
using Odin.Hosting.UnifiedV2.Authentication.Policy;
using Odin.Services.Admin.Tenants;
using Odin.Services.Background;
using Odin.Services.Base;
using Odin.Services.Certificate;
using Odin.Services.Configuration;
using Odin.Services.Dns.Health;
using Odin.Services.Dns;
using Odin.Services.Dns.PowerDns;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Email;
using Odin.Services.Email.Dkim;
using Odin.Services.Email.Mailbox;
using Odin.Services.Email.Relay;
using Odin.Services.JobManagement;
using Odin.Services.LastSeen;
using Odin.Services.Registry;
using Odin.Services.Registry.PayloadMove;
using Odin.Services.Registry.Registration;
using Odin.Services.Security.Email;
using Odin.Services.Tenant.Container;
using StackExchange.Redis;

namespace Odin.Hosting;

public static class SystemServices
{
    //

    internal static IServiceCollection ConfigureSystemServices(this IServiceCollection services, OdinConfiguration config)
    {
        services.AddSingleton(config);

        services.Configure<KestrelServerOptions>(options => { options.AllowSynchronousIO = true; });
        services.Configure<HostOptions>(options => { options.ShutdownTimeout = TimeSpan.FromSeconds(config.Host.ShutdownTimeoutSeconds); });

        services.AddSingleton<IDynamicHttpClientFactory, DynamicHttpClientFactory>();
        services.AddSingleton<ISystemHttpClient, SystemHttpClient>();
        services.AddSingleton<FileReaderWriter>();
        services.AddSingleton<StagedFileDeleter>();
        services.AddSingleton<IForgottenTasks, ForgottenTasks>();
        services.AddSingleton<ISystemDomains, SystemDomains>();
        services.AddSingleton<ILastSeenService, LastSeenService>();
        services.AddSingleton<MemoryDiagnostics>();

        services.AddControllers(options => options.ModelBinderProviders.Insert(0, new OdinSlugModelBinderProvider()))
            .AddJsonOptions(options =>
            {
                foreach (var c in OdinSystemSerializer.JsonSerializerOptions!.Converters)
                {
                    options.JsonSerializerOptions.Converters.Add(c);
                }

                options.JsonSerializerOptions.IncludeFields = OdinSystemSerializer.JsonSerializerOptions.IncludeFields;
                options.JsonSerializerOptions.Encoder = OdinSystemSerializer.JsonSerializerOptions.Encoder;
                options.JsonSerializerOptions.MaxDepth = OdinSystemSerializer.JsonSerializerOptions.MaxDepth;
                options.JsonSerializerOptions.NumberHandling = OdinSystemSerializer.JsonSerializerOptions.NumberHandling;
                options.JsonSerializerOptions.ReferenceHandler = OdinSystemSerializer.JsonSerializerOptions.ReferenceHandler;
                options.JsonSerializerOptions.WriteIndented = OdinSystemSerializer.JsonSerializerOptions.WriteIndented;
                options.JsonSerializerOptions.AllowTrailingCommas = OdinSystemSerializer.JsonSerializerOptions.AllowTrailingCommas;
                options.JsonSerializerOptions.DefaultBufferSize = OdinSystemSerializer.JsonSerializerOptions.DefaultBufferSize;
                options.JsonSerializerOptions.DefaultIgnoreCondition = OdinSystemSerializer.JsonSerializerOptions.DefaultIgnoreCondition;
                options.JsonSerializerOptions.DictionaryKeyPolicy = OdinSystemSerializer.JsonSerializerOptions.DictionaryKeyPolicy;
                options.JsonSerializerOptions.PropertyNamingPolicy = OdinSystemSerializer.JsonSerializerOptions.PropertyNamingPolicy;
                options.JsonSerializerOptions.ReadCommentHandling = OdinSystemSerializer.JsonSerializerOptions.ReadCommentHandling;
                options.JsonSerializerOptions.UnknownTypeHandling = OdinSystemSerializer.JsonSerializerOptions.UnknownTypeHandling;
                options.JsonSerializerOptions.IgnoreReadOnlyFields = OdinSystemSerializer.JsonSerializerOptions.IgnoreReadOnlyFields;
                options.JsonSerializerOptions.IgnoreReadOnlyProperties = OdinSystemSerializer.JsonSerializerOptions
                    .IgnoreReadOnlyProperties;
                options.JsonSerializerOptions.PropertyNameCaseInsensitive = OdinSystemSerializer.JsonSerializerOptions
                    .PropertyNameCaseInsensitive;
            });

        //Note: this product is designed to avoid use of the HttpContextAccessor in the services
        //All params should be passed into to the services using DotYouContext
        services.AddHttpContextAccessor();
        services.AddResponseCompression(options => { options.EnableForHttps = true; });

        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(c =>
        {
            c.IgnoreObsoleteActions();
            c.IgnoreObsoleteProperties();
            c.ResolveConflictingActions(apiDescriptions => apiDescriptions.First());
            c.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory,
                $"{Assembly.GetExecutingAssembly().GetName().Name}.xml"));
            c.EnableAnnotations();
            
            c.SwaggerDoc("v1", new()
            {
                Title = "Odin API",
                Version = "v1"
            });

            c.SwaggerDoc("v2", new()
            {
                Title = "Odin API v2",
                Version = "v2"
            });
            
            c.SwaggerDoc("owner-v1", new()
            {
                Title = "Odin API v2",
                Version = "OwnerV1"
            });
            
            c.SwaggerDoc("peer-v1", new ()
            {
                Title = "Peer2Peer",
                Version = "v1"
            });
            
            c.SwaggerDoc("admin-v1", new ()
            {
                Title = "Admin V1",
                Version = "AdminV1"
            });
            
            // Ensure actions land in the correct doc based on GroupName
            c.DocInclusionPredicate((docName, apiDesc) =>
            {
                var group = apiDesc.GroupName ?? "v1"; // default group is v1
                return group == docName;
            });

        });

        services.AddCorsPolicies();

        services.AddAuthentication(options => { })
            .AddOwnerAuthentication()
            .AddYouAuthAuthentication()
            .AddPeerCapiAuthentication(PeerAuthConstants.TransitCapiAuthScheme)
            .AddPeerCapiAuthentication(PeerAuthConstants.PublicTransitAuthScheme)
            .AddPeerCapiAuthentication(PeerAuthConstants.FeedAuthScheme)
            .AddSystemAuthentication()
            .AddUnifiedAuthentication();

        services.AddAuthorization(policy =>
        {
            OwnerPolicies.AddPolicies(policy);
            SystemPolicies.AddPolicies(policy);
            YouAuthPolicies.AddPolicies(policy);
            PeerPerimeterPolicies.AddPolicies(policy, PeerAuthConstants.TransitCapiAuthScheme);
            PeerPerimeterPolicies.AddPolicies(policy, PeerAuthConstants.PublicTransitAuthScheme);
            UnifiedPolicies.AddPolicies(policy);
        });

        // In production, the React files will be served from this directory
        services.AddSpaStaticFiles(configuration => { configuration.RootPath = "client/"; });

        services.AddSingleton<IIdentityRegistry>(sp => new FileSystemIdentityRegistry(
            sp.GetRequiredService<ILogger<FileSystemIdentityRegistry>>(),
            sp.GetRequiredService<ICertificateService>(),
            sp.GetRequiredService<ISystemHttpClient>(),
            sp.GetRequiredService<IMultiTenantContainer>(),
            TenantServices.ConfigureTenantServices,
            config));

        services.AddSingleton(new CertificateStorageKey(config.CertificateRenewal.StorageKey));
        services.AddSingleton(new AcmeAccountConfig
        {
            AcmeContactEmail = config.CertificateRenewal.CertificateAuthorityAssociatedEmail,
        });
        services.AddSingleton<ILookupClient>(new LookupClient());

        services.AddScoped<IIdentityRegistrationService, IdentityRegistrationService>();
        services.AddSingleton<InvitationCodeServiceClient>();
        services.AddSingleton<SignupGuardClient>();

        services.AddSingleton<IAuthoritativeDnsLookup, AuthoritativeDnsLookup>();
        services.AddSingleton<IDnssecLookup, DnssecLookup>();
        services.AddSingleton<IDnsLookupService, DnsLookupService>();
        services.AddSingleton<DnsHealthService>();

        services.AddSingleton<IDnsRestClient>(sp => new PowerDnsRestClient(
            sp.GetRequiredService<ILogger<PowerDnsRestClient>>(),
            sp.GetRequiredService<IDynamicHttpClientFactory>(),
            new Uri($"https://{config.Registry.PowerDnsHostAddress}/api/v1"),
            config.Registry.PowerDnsApiKey));

        services.AddSingleton<ICertesAcme>(sp => new CertesAcme(
            sp.GetRequiredService<ILogger<CertesAcme>>(),
            sp.GetRequiredService<ISystemLevel2Cache<CertesAcme>>(),
            sp.GetRequiredService<IDynamicHttpClientFactory>(),
            config.CertificateRenewal.UseCertificateAuthorityProductionServers));

        services.AddSingleton<ICertificateStore, CertificateStore>();
        services.AddSingleton<ICertificateService, CertificateService>();

        // The host's own mail goes through SMTP2GO; with no relay or no Email:Relay:SystemFromEmail
        // nothing calls it (Email.Relay.SendsSystemMail)
        services.AddSingleton<Smtp2GoApi>();
        services.AddSingleton<IEmailSender, Smtp2GoEmailSender>();

        services.AddSingleton(new DkimStorageKey(config.Email.DkimStorageKey));
        services.AddSingleton<IDkimStore, DkimStore>();
        if (config.Email.Stalwart.IsConfigured)
        {
            services.AddSingleton<IMailboxProvider, StalwartMailboxProvider>();
        }
        else
        {
            services.AddSingleton<IMailboxProvider, NullMailboxProvider>();
        }

        // Outbound relay for tenant mail. Same null-object seam as the mailbox provider: the
        // rest of the code never branches on whether a relay exists, it just gets one that
        // does nothing. Default config has no relay, so this is the shipped behaviour.
        if (config.Email.Relay.Provider == OdinConfiguration.RelayProvider.Smtp2Go)
        {
            services.AddSingleton<IMailRelayProvider, Smtp2GoRelayProvider>();
        }
        else
        {
            services.AddSingleton<IMailRelayProvider, NullMailRelayProvider>();
        }
        services.AddSingleton<IMailRelayFailureStore, MailRelayFailureStore>();

        // Recovery links go out by email only; tests swap this to read them (#1866)
        services.AddSingleton<IRecoveryNotificationSink, NullRecoveryNotificationSink>();

        services.AddSingleton(sp => new AdminApiRestrictedAttribute(
            sp.GetRequiredService<ILogger<AdminApiRestrictedAttribute>>(),
            config.Admin.ApiEnabled,
            config.Admin.ApiKey,
            config.Admin.ApiKeyHttpHeaderName,
            config.Admin.ApiPort,
            config.Admin.Domain));

        services.AddSingleton(new RegistrationRestrictedAttribute(config.Registry.ProvisioningEnabled));
        services.AddSingleton(new PayloadMoveRestrictedAttribute(config.PayloadMove.SourceEnabled, config.Registry.ProvisioningDomain));
        services.AddSingleton(new PlanServiceRestrictedAttribute(config.Registry.AccountServiceApiKey, config.Registry.ProvisioningDomain));

        services.AddTransient<ITenantAdmin, TenantAdmin>();
        services.AddTransient<PayloadMoveSource>();
        services.AddTransient<PayloadMoveAdmin>();

        services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(Assembly.GetExecutingAssembly()));

        services.AddIpRateLimiter(config.Host.IpRateLimitRequestsPerSecond);

        if (config.Redis.Enabled)
        {
            services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(config.Redis.Configuration));
        }

        if (config.Redis.Enabled)
        {
            // Distributed lock:
            services.AddSingleton<INodeLock, RedisLock>();
        }
        else
        {
            // Node-wide lock:
            services.AddSingleton<INodeLock, NodeLock>();
        }

        services.AddCoreCacheServices(new CacheConfiguration
        {
            MemoryCacheSizeLimit = config.Cache.MemoryCacheSizeLimit,
            MemoryCacheCompactionPercentage = config.Cache.MemoryCacheCompactionPercentage,
            Level2CacheType = config.Cache.Level2CacheType,
        });

        // We currently don't use asp.net data protection, but we need to configure it to avoid warnings
        services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(config.Host.DataProtectionKeyPath));

        // S3 storage
        if (config.S3Storage.Enabled)
        {
            services.AddAmazonS3Client(
                config.S3Storage.AccessKey,
                config.S3Storage.SecretAccessKey,
                config.S3Storage.ServiceUrl,
                config.S3Storage.Region,
                config.S3Storage.ForcePathStyle);
        }

        // S3 Payload storage
        if (config.S3Payload.Enabled)
        {
            if (!config.S3Storage.Enabled)
            {
                throw new OdinSystemException("S3Payload is enabled, but S3Storage is not enabled.");
            }
            services.AddS3AwsPayloadStorage(config.S3Payload.BucketName, config.S3Payload.RootPath,
                config.S3Storage.CopyPartSizeBytes, config.S3Storage.MultipartCopyThresholdBytes);
        }

        return services;
    }

    //

    internal static ContainerBuilder ConfigureSystemServices(this ContainerBuilder builder, OdinConfiguration config)
    {
        builder.RegisterModule(new LoggingAutofacModule());
        builder.RegisterModule(new MultiTenantAutofacModule());

        builder.AddSystemBackgroundServices(config);
        builder.AddJobManagerServices();

        // Global database services
        builder.AddDatabaseServices();

        // System database services
        switch (config.Database.Type)
        {
            case DatabaseType.Sqlite:
                builder.AddSqliteSystemDatabaseServices(Path.Combine(config.Host.SystemDataRootPath, "sys.db"));
                break;
            case DatabaseType.Postgres:
                builder.AddPgsqlSystemDatabaseServices(config.Database.ConnectionString);
                break;
            default:
                throw new OdinSystemException("Unsupported database type");
        }

        // Global cache services
        builder.AddSystemCaches();

        // Global PubSub services
        builder.AddSystemPubSub(config.Redis.Enabled);

        return builder;
    }

    //
}