using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using NUnit.Framework.Legacy;
using Odin.Core;
using Odin.Core.Cryptography;
using Odin.Core.Exceptions;
using Odin.Core.Http;
using Odin.Core.Identity;
using Odin.Core.Logging.Statistics.Serilog;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Util;
using Odin.Hosting.Tests._Universal.ApiClient.App;
using Odin.Hosting.Tests._Universal.ApiClient.Owner;
using Odin.Hosting.Tests.AppAPI.ApiClient;
using Odin.Hosting.Tests.AppAPI.Utils;
using Odin.Hosting.Tests.OwnerApi.ApiClient;
using Odin.Hosting.Tests.OwnerApi.Utils;
using Odin.Services.Authentication.Owner;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Registry;
using Odin.Services.Tenant.Container;
using Autofac;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Test.Helpers.Logging;
using Refit;
using Serilog.Events;
using System;
using Odin.Hosting.Tests._V2.ApiClient;
using Testcontainers.Minio;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace Odin.Hosting.Tests
{
    public class WebScaffold
    {
        /// <summary>
        /// This key is used in transition while both adding multi-payload support AND shifting tests
        /// to use the client api (where each test will support it's own payload key)
        /// </summary>
        public const string PAYLOAD_KEY = "test_key";

        // count TIME_WAIT: netstat -p tcp | grep TIME_WAIT | wc -l
        public static readonly IDynamicHttpClientFactory HttpClientFactory =
            new DynamicHttpClientFactory(NullLogger<DynamicHttpClientFactory>.Instance);

        public const string HttpPort = "8080";
        public const string HttpsPort = "8443";
        public const string AdminPort = "4444";

        private readonly string _folder;


        // private readonly string _password = "EnSøienØ";
        private IHost _webserver;

        // What this fixture's envOverrides replaced: environment variables are process-wide, so without putting
        // them back one fixture's configuration leaks into every fixture that runs after it
        private readonly Dictionary<string, string> _environmentBeforeOverrides = new();

        private readonly OwnerApiTestUtils _oldOwnerApi;

        // private readonly OwnerApiClient _ownerApiClient;
        private AppApiTestUtils _appApi;
        private ScenarioBootstrapper _scenarios;
        private readonly string _uniqueSubPath;
        private string _testInstancePrefix;
        private Action<Dictionary<LogEventLevel, List<LogEvent>>> _assertLogEvents;

        public Guid SystemProcessApiKey = Guid.NewGuid();

        public IServiceProvider Services => _webserver.Services;
        public ILogger<WebScaffold> Logger { get; }

#if RUN_POSTGRES_TESTS
        protected PostgreSqlContainer PostgresContainer;
#endif

#if RUN_REDIS_TESTS
        protected RedisContainer  RedisContainer;
#endif

#if RUN_S3_TESTS
        protected MinioContainer MinioContainer = null!;
#endif

        public WebScaffold(string folder, string fixedSubPath = null)
        {
            this._folder = folder;
            this._uniqueSubPath = fixedSubPath ?? Guid.NewGuid().ToString();
            _oldOwnerApi = new OwnerApiTestUtils(SystemProcessApiKey);

            // NOTE: we create a separate logger for the scaffold to avoid mixing with the host logger.
            // Logging errors in the scaffold logger will NOT fail tests.
            // You can get the host logger like this: Services.GetRequiredService<ILogger<WebScaffold>>();
            Logger = TestLogFactory.CreateConsoleLogger<WebScaffold>(LogEventLevel.Verbose);
        }

        public void RunBeforeAnyTests(
            bool initializeIdentity = true,
            bool setupOwnerAccounts = true,
            Dictionary<string, string> envOverrides = null,
            List<TestIdentity> testIdentities = null
        )
        {
            // Default to all identities
            TestIdentities.SetCurrent(testIdentities);
            CryptographyConstants.ITERATIONS = 3; // Override for tests

            // This will trigger any finalizers that are waiting to be run.
            // This is useful to verify that all db's are correctly disposed.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            _assertLogEvents = null;
            _testInstancePrefix = Guid.NewGuid().ToString("N");

            Environment.SetEnvironmentVariable("Database__Type", "sqlite");
#if RUN_POSTGRES_TESTS
            PostgresContainer = new PostgreSqlBuilder("postgres:latest")
                .WithDatabase("odin")
                .WithUsername("odin")
                .WithPassword("odin")
                .Build();
            PostgresContainer.StartAsync().GetAwaiter().GetResult();
            Environment.SetEnvironmentVariable("Database__Type", "postgres");
            Environment.SetEnvironmentVariable("Database__ConnectionString", PostgresContainer.GetConnectionString());
            // Environment.SetEnvironmentVariable("Serilog__MinimumLevel__Override__Odin.Core.Storage.Database.System.Connection.ScopedSystemConnectionFactory", "Verbose");
            // Environment.SetEnvironmentVariable("Serilog__MinimumLevel__Override__Odin.Core.Storage.Database.Identity.Connection.ScopedIdentityConnectionFactory", "Verbose");
#endif

            Environment.SetEnvironmentVariable("Redis__Enabled", "false");
#if RUN_REDIS_TESTS
            RedisContainer = new RedisBuilder("redis:latest")
                .Build();
            RedisContainer.StartAsync().GetAwaiter().GetResult();
            Environment.SetEnvironmentVariable("Redis__Enabled", "true");
            Environment.SetEnvironmentVariable("Redis__Configuration", RedisContainer.GetConnectionString());
            Environment.SetEnvironmentVariable("Cache__Level2CacheType", "redis");
#endif

            Environment.SetEnvironmentVariable("S3Storage__Enabled", "false");
            Environment.SetEnvironmentVariable("S3Payload__Enabled", "false");
#if RUN_S3_TESTS
            Logger.LogInformation("Starting Minio S3 container for tests");
            MinioContainer = new MinioBuilder("rustfs/rustfs:1.0.0")
                .WithUsername("minioadmin")
                .WithPassword("minioadmin123")
                .Build();
            MinioContainer.StartAsync().GetAwaiter().GetResult();
            Environment.SetEnvironmentVariable("S3Storage__Enabled", "true");
            Environment.SetEnvironmentVariable("S3Storage__AccessKey", MinioContainer.GetAccessKey());
            Environment.SetEnvironmentVariable("S3Storage__SecretAccessKey", MinioContainer.GetSecretKey());
            Environment.SetEnvironmentVariable("S3Storage__ServiceUrl", MinioContainer.GetConnectionString());
            Environment.SetEnvironmentVariable("S3Storage__Region", "meh");
            Environment.SetEnvironmentVariable("S3Storage__ForcePathStyle", "true");
            Environment.SetEnvironmentVariable("S3Payload__Enabled", "true");
            Environment.SetEnvironmentVariable("S3Payload__BucketName", "odin-payloads");
#endif

            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");

            Environment.SetEnvironmentVariable("Development__SslSourcePath", "./https/");
            Environment.SetEnvironmentVariable("Development__PreconfiguredDomains",
                $"[{string.Join(",", TestIdentities.InitializedIdentities.Values.Select(v => $"\"{v.OdinId}\""))}]");

            Environment.SetEnvironmentVariable("Registry__ProvisioningDomain", "provisioning.dotyou.cloud");
            Environment.SetEnvironmentVariable("Registry__ManagedDomains", "[\"dev.dotyou.cloud\"]");
            Environment.SetEnvironmentVariable("Registry__DnsTargetRecordType", "[\"dev.dotyou.cloud\"]");
            Environment.SetEnvironmentVariable("Registry__DnsTargetAddress", "[\"dev.dotyou.cloud\"]");

            Environment.SetEnvironmentVariable("Registry__DnsRecordValues__ApexARecords", "[\"127.0.0.1\"]");
            Environment.SetEnvironmentVariable("Registry__DnsRecordValues__ApexAliasRecord", "provisioning.dotyou.cloud");
            Environment.SetEnvironmentVariable("Registry__DnsRecordValues__CApiCnameTarget", "");
            Environment.SetEnvironmentVariable("Registry__DnsRecordValues__FileCnameTarget", "");

            List<OdinId> devAutoPlayers =
            [
                new OdinId("tom.dotyou.cloud"),
                new OdinId("collab.dotyou.cloud"),
                new OdinId("merry.dotyou.cloud"),
                new OdinId("pippin.dotyou.cloud"),
            ];

            Environment.SetEnvironmentVariable("Registry__AutomatedIdentityKey", "e36f5077-bec3-4410-89fe-5bc822dc4c8d");
            Environment.SetEnvironmentVariable("Registry__AutomatedPasswordRecoveryIdentities",
                OdinSystemSerializer.Serialize(devAutoPlayers));

            Environment.SetEnvironmentVariable("Host__TenantDataRootPath", Path.Combine(TestDataPath, "tenants"));
            Environment.SetEnvironmentVariable("Host__SystemDataRootPath", Path.Combine(TestDataPath, "system"));
            Environment.SetEnvironmentVariable("Host__IPAddressListenList__0__HttpPort", HttpPort);
            Environment.SetEnvironmentVariable("Host__IPAddressListenList__0__HttpsPort", HttpsPort);
            Environment.SetEnvironmentVariable("Host__IPAddressListenList__0__Ip", "*");
            Environment.SetEnvironmentVariable("Host__SystemProcessApiKey", SystemProcessApiKey.ToString());
            Environment.SetEnvironmentVariable("Host__IpRateLimitRequestsPerSecond", int.MaxValue.ToString());

            Environment.SetEnvironmentVariable("Host__ClientRegistrationThreshold", int.MaxValue.ToString());
            Environment.SetEnvironmentVariable("Host__ClientRegistrationWindowThreshold", int.MaxValue.ToString());
            
            Environment.SetEnvironmentVariable("Logging__LogFilePath", LogFilePath);
            Environment.SetEnvironmentVariable("Logging__EnableStatistics", "true");

            Console.WriteLine($"Data path: [{TestDataPath}]");
            Console.WriteLine($"Log file Path: [{LogFilePath}]");

            Environment.SetEnvironmentVariable("BackgroundServices__EnsureCertificateProcessorIntervalSeconds", "1000");

            Environment.SetEnvironmentVariable("CertificateRenewal__NumberOfCertificateValidationTries", "3");
            Environment.SetEnvironmentVariable("CertificateRenewal__UseCertificateAuthorityProductionServers", "false");
            Environment.SetEnvironmentVariable("CertificateRenewal__CertificateAuthorityAssociatedEmail", "email@nowhere.com");
            Environment.SetEnvironmentVariable("CertificateRenewal__CsrCountryName", "US");
            Environment.SetEnvironmentVariable("CertificateRenewal__CsrState", "CA");
            Environment.SetEnvironmentVariable("CertificateRenewal__CsrLocality", "Berkeley");
            Environment.SetEnvironmentVariable("CertificateRenewal__CsrOrganization", "YF");
            Environment.SetEnvironmentVariable("CertificateRenewal__CsrOrganizationUnit", "Dev");

            // Tests must never send mail. Explicit rather than relying on the default:
            // these are process-wide, so one fixture enabling it would leak into the rest.
            Environment.SetEnvironmentVariable("Email__Relay__Provider", "None");

            // The STUN responder stays on so every fixture runs its real start/stop path, but on
            // an ephemeral loopback port: the default 3478 would clash with a running dev host.
            Environment.SetEnvironmentVariable("Stun__BindAddress", "127.0.0.1");
            Environment.SetEnvironmentVariable("Stun__Port", "0");

            Environment.SetEnvironmentVariable("Admin__ApiEnabled", "true");
            Environment.SetEnvironmentVariable("Admin__ApiKey", "your-secret-api-key-here");
            Environment.SetEnvironmentVariable("Admin__ApiKeyHttpHeaderName", "Odin-Admin-Api-Key");
            Environment.SetEnvironmentVariable("Admin__ApiPort", AdminPort);
            Environment.SetEnvironmentVariable("Admin__Domain", "admin.dotyou.cloud");

            if (envOverrides != null)
            {
                foreach (var (key, value) in envOverrides)
                {
                    _environmentBeforeOverrides.TryAdd(key, Environment.GetEnvironmentVariable(key));
                    Environment.SetEnvironmentVariable(key, value);
                }
            }

            CreateData();
            CreateLogs();

            _webserver = Program.CreateHostBuilder([]).Build().BeforeApplicationStarting([]);
            _webserver.Start();

            if (setupOwnerAccounts)
            {
                Parallel.ForEach(TestIdentities.InitializedIdentities.Values.Select(i => i.OdinId),
                    odinId =>
                    {
                        try
                        {
                            _oldOwnerApi.SetupOwnerAccount(odinId, initializeIdentity).GetAwaiter().GetResult();
                        }
                        catch (Exception ex)
                        {
                            // SEB:NOTE we have a race condition somewhere. Hopefully this will help us identify it.
                            Logger.LogError(ex, "Parallel.ForEach: {error}", ex.Message);
                            throw;
                        }
                    });
            }

            _appApi = new AppApiTestUtils(_oldOwnerApi);
            _scenarios = new ScenarioBootstrapper(_oldOwnerApi, _appApi);
        }

        public void RunAfterAnyTests(Action<Dictionary<LogEventLevel, List<LogEvent>>> assertLogEvents = null)
        {
            var logEvents = Services.GetRequiredService<ILogEventMemoryStore>().GetLogEvents();

            if (null != _webserver)
            {
                _webserver.StopAsync().GetAwaiter().GetResult();
                _webserver.Dispose();
            }

            foreach (var (key, value) in _environmentBeforeOverrides)
            {
                Environment.SetEnvironmentVariable(key, value);
            }
            _environmentBeforeOverrides.Clear();

#if RUN_POSTGRES_TESTS
            PostgresContainer?.DisposeAsync().AsTask().Wait();
            PostgresContainer = null;
#endif

#if RUN_REDIS_TESTS
            RedisContainer?.StopAsync().Wait();
            RedisContainer?.DisposeAsync().AsTask().Wait();
            RedisContainer = null;
#endif

#if RUN_S3_TESTS
            MinioContainer?.StopAsync().Wait();
            MinioContainer?.DisposeAsync().AsTask().Wait();
            MinioContainer = null;
#endif

            this.DeleteData();
            this.DeleteLogs();

            // This will trigger any finalizers that are waiting to be run.
            // This is useful to verify that all db's are correctly disposed.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            // Make sure this is last so it doesnt mess up the rest of the cleanup
            AssertLogEvents(logEvents, assertLogEvents);
        }

        /// <summary>The identity's registry id, as its paths and jobs are keyed</summary>
        public Guid IdOf(TestIdentity identity) =>
            Services.GetRequiredService<IIdentityRegistry>().ResolveId(identity.OdinId.DomainName)!.Value;

        /// <summary>A scope in the identity's own container, for resolving its tenant services in a test</summary>
        public ILifetimeScope TenantScope(TestIdentity identity, string tag) =>
            Services.GetRequiredService<IMultiTenantContainer>().GetTenantScope(identity.OdinId.DomainName).BeginLifetimeScope(tag);

        /// <summary>
        /// Gives each of <paramref name="identities"/> the Chat drive an identity made before it was created Private (#2418)
        /// has, and keeps: Server Share, with the Chat circle and the Chat app's registration
        /// (<see cref="OlderIdentityDrives"/>).  For a fixture that uses the Chat drive as a Server Share drive; an identity
        /// made now has no Chat drive until its owner's browser makes it.
        /// </summary>
        public async Task GiveTheChatDriveAnOlderIdentityHasAsync(params TestIdentity[] identities)
        {
            foreach (var identity in identities)
            {
                await using var scope = TenantScope(identity, "older-identitys-chat-drive");
                var ownerContext = new OdinContext();
                await scope.Resolve<OwnerAuthenticationService>().UpdateOdinContextAsync(
                    OldOwnerApi.GetOwnerAuthContext(identity.OdinId).AuthenticationResult, new OdinClientContext(), ownerContext);
                ownerContext.Caller.AssertHasMasterKey();
                await OlderIdentityDrives.GiveChatAsync(scope, ownerContext);
            }
        }

        public OwnerApiTestUtils OldOwnerApi =>
            this._oldOwnerApi ?? throw new NullReferenceException("Check if the owner app was initialized in method RunBeforeAnyTests");

        public OwnerApiClient CreateOwnerApiClient(TestIdentity identity)
        {
            return new OwnerApiClient(this._oldOwnerApi, identity);
        }

        public OwnerApiClientRedux CreateOwnerApiClientRedux(TestIdentity identity)
        {
            return new OwnerApiClientRedux(this._oldOwnerApi, identity);
        }

        public OwnerV2ClientCollection CreateOwnerV2ClientCollection(TestIdentity identity)
        {
            return new OwnerV2ClientCollection(this._oldOwnerApi, identity);
        }
        
        public AppApiClientRedux CreateAppApiClientRedux(OdinId identity, ClientAccessToken accessToken)
        {
            return new AppApiClientRedux(identity, accessToken.ToAuthenticationToken(), accessToken.SharedSecret.GetKey());
        }

        public AppApiClient CreateAppClient(TestIdentity identity, Guid appId)
        {
            return new AppApiClient(this._oldOwnerApi, identity, appId);
        }

        public AppApiTestUtils AppApi => this._appApi ??
                                         throw new NullReferenceException(
                                             "Check if the owner app was initialized in method RunBeforeAnyTests");

        public ScenarioBootstrapper Scenarios => this._scenarios ?? throw new NullReferenceException("");

        /// <summary>
        /// Creates an http client that has a cookie jar but no authentication tokens.  This is useful for testing token exchanges.
        /// </summary>
        /// <returns></returns>
        public HttpClient CreateAnonymousApiHttpClient(OdinId identity, FileSystemType fileSystemType = FileSystemType.Standard)
        {
            var client = HttpClientFactory.CreateClient($"AnonymousApiHttpClient_{identity}");
            client.Timeout = TimeSpan.FromMinutes(15);
            client.DefaultRequestHeaders.Add(OdinHeaderNames.FileSystemTypeHeader, Enum.GetName(fileSystemType));
            client.BaseAddress = new Uri($"https://{identity}:{HttpsPort}");
            return client;
        }


        public T RestServiceFor<T>(HttpClient client, byte[] sharedSecret)
        {
            return RefitCreator.RestServiceFor<T>(client, sharedSecret.ToSensitiveByteArray());
        }

        /// <summary>
        /// Creates a Refit service using the shared secret encrypt/decrypt wrapper
        /// </summary>
        public T RestServiceFor<T>(HttpClient client, SensitiveByteArray sharedSecret)
        {
            return RefitCreator.RestServiceFor<T>(client, sharedSecret);
        }

        public static OdinClientErrorCode GetErrorCode(ApiException apiException)
        {
            var problemDetails = OdinSystemSerializer.Deserialize<ProblemDetails>(apiException.Content!);
            ClassicAssert.IsNotNull(problemDetails);
            return Enum.Parse<OdinClientErrorCode>(problemDetails.Extensions["errorCode"].ToString()!, true);
        }

        private void CreateData()
        {
            Directory.CreateDirectory(TestDataPath);
            Directory.CreateDirectory(LogFilePath);
        }

        public void DeleteData()
        {
            if (Directory.Exists(TestDataPath))
            {
                Console.WriteLine($"Removing data in [{TestDataPath}]");
                Directory.Delete(TestDataPath, true);
            }

            if (Directory.Exists(LogFilePath))
            {
                Console.WriteLine($"Removing data in [{LogFilePath}]");
                Directory.Delete(LogFilePath, true);
            }
        }

        private void CreateLogs()
        {
            Directory.CreateDirectory(LogFilePath);
        }

        private void DeleteLogs()
        {
            if (Directory.Exists(LogFilePath))
            {
                Console.WriteLine($"Removing data in [{LogFilePath}]");
                Directory.Delete(LogFilePath, true);
            }
        }

        public string TestPayloadPath
        {
            get
            {
                var p = PathUtil.Combine(Path.DirectorySeparatorChar.ToString(), "tmp", "payloads", _uniqueSubPath, "dotyoudata", _folder);
                string x = isDev ? PathUtil.Combine(home, p.Substring(1)) : p;
                return Path.Combine(_testInstancePrefix, x);
            }
        }

        public string TestDataPath
        {
            get
            {
                var p = PathUtil.Combine(Path.DirectorySeparatorChar.ToString(), "tmp", "testsdata", _uniqueSubPath, "data", _folder);
                string x = isDev ? PathUtil.Combine(home, p.Substring(1)) : p;
                return Path.Combine(_testInstancePrefix, x);
            }
        }

        private bool isDev => Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") == "Development";
        private string home => Environment.GetEnvironmentVariable("HOME") ?? Environment.GetEnvironmentVariable("HOMEPATH");

        private string LogFilePath
        {
            get
            {
                var p = PathUtil.Combine(Path.DirectorySeparatorChar.ToString(), "tmp", "testsdata", _uniqueSubPath, "logs", _folder);
                string x = isDev ? PathUtil.Combine(home, p.Substring(1)) : p;
                return Path.Combine(_testInstancePrefix, x);
            }
        }

#if CI_GITHUB
        public TimeSpan DebugTimeout { get; } = TimeSpan.FromMinutes(3);
#else
        public TimeSpan DebugTimeout { get; } = TimeSpan.FromMinutes(60);
#endif
        /// <summary>
        /// Total transitionary hack method until i refactor the API clients 
        /// </summary>
        public static UploadManifestPayloadDescriptor CreatePayloadDescriptorFrom(string payloadKey, bool excludeIv = false,
            params ThumbnailDescriptor[] thumbs)
        {
            var thumbList = thumbs?.Select(t => new UploadedManifestThumbnailDescriptor()
            {
                ThumbnailKey = t.GetFilename(WebScaffold.PAYLOAD_KEY),
                PixelWidth = t.PixelWidth,
                PixelHeight = t.PixelHeight
            });

            return new()
            {
                Iv = excludeIv ? null : ByteArrayUtil.GetRndByteArray(16),
                PayloadKey = payloadKey,
                Thumbnails = thumbList
            };
        }

        //

        public void AssertLogEvents(Action<Dictionary<LogEventLevel, List<LogEvent>>> assertLogEvents = null)
        {
            var logEvents = Services.GetRequiredService<ILogEventMemoryStore>().GetLogEvents();
            AssertLogEvents(logEvents, assertLogEvents);
        }

        public Dictionary<LogEventLevel, List<LogEvent>> GetLogEvents()
        {
            var logEvents = Services.GetRequiredService<ILogEventMemoryStore>().GetLogEvents();
            return logEvents;
        }

        public void DumpLogEventsToConsole()
        {
            Console.WriteLine("--------======== Log Events Begin ========--------");

            var logEvents = new List<LogEvent>();
            var keyedLogEvents = GetLogEvents();
            foreach (var (level, events) in keyedLogEvents)
            {
                logEvents.AddRange(events);
            }

            logEvents.Sort((a, b) => a.Timestamp < b.Timestamp ? -1 : 1);
            foreach (var logEvent in logEvents)
            {
                Console.WriteLine($"{logEvent.Timestamp.ToUnixTimeMilliseconds()} {logEvent.RenderMessage()}");
            }

            Console.WriteLine("--------======== Log Events End ========--------");
        }

        public void ClearLogEvents()
        {
            Services.GetRequiredService<ILogEventMemoryStore>().Clear();
        }

        public void ClearAssertLogEventsAction()
        {
            _assertLogEvents = null;
        }

        public void SetAssertLogEventsAction(Action<Dictionary<LogEventLevel, List<LogEvent>>> logEventsAction)
        {
            _assertLogEvents = logEventsAction;
        }

        private void AssertLogEvents(
            Dictionary<LogEventLevel, List<LogEvent>> logEvents,
            Action<Dictionary<LogEventLevel, List<LogEvent>>> assertLogEvents)
        {
            _assertLogEvents ??= assertLogEvents ?? DefaultAssertLogEvents;
            _assertLogEvents(logEvents);
        }

        private static void DefaultAssertLogEvents(Dictionary<LogEventLevel, List<LogEvent>> logEvents)
        {
            LogEvents.DumpErrorEvents(logEvents);
            LogEvents.AssertEvents(logEvents);
        }

        public void AssertHasDebugLogEvent(string message, int count)
        {
            var logEvents = GetLogEvents();
            var expectedEvent = logEvents[LogEventLevel.Debug].Where(l => l.RenderMessage() == message);
            ClassicAssert.IsTrue(expectedEvent.Count() == count);
        }

        public async Task<string> WaitForLogPropertyValue(string propertyName, LogEventLevel logLevel, TimeSpan? maxWaitTime = null)
        {
            var maxWait = maxWaitTime ?? TimeSpan.FromSeconds(180);

            var logEvents = Services.GetRequiredService<ILogEventMemoryStore>().GetLogEvents();

            var sw = Stopwatch.StartNew();

            while (true)
            {
                var infoEvents = logEvents[logLevel];
                infoEvents.Reverse(); // note: we reverse since we are always looking for the most recent property
                foreach (var infoEvent in infoEvents)
                {
                    if (infoEvent.Properties.TryGetValue(propertyName, out var value))
                    {
                        return value?.ToString();
                    }
                }

                if (sw.Elapsed > maxWait)
                {
                    throw new TimeoutException($"Failed waiting to find log property {propertyName} in logLevel {logLevel}");
                }

                await Task.Delay(100);
            }
        }
    }
}