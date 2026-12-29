using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Http;
using Odin.Core.Json;
using Odin.Core.Identity;
using Odin.Core.Storage.Cache;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.System;
using Odin.Core.Storage.Database.System.Table;
using Odin.Core.Storage.Factory;
using Odin.Core.Storage.ObjectStorage;
using Odin.Core.Storage.PubSub;
using Odin.Core.Threading;
using Odin.Core.Time;
using Odin.Core.Trie;
using Odin.Core.Util;
using Odin.Services.AppNotifications.WebSocket;
using Odin.Services.Background;
using Odin.Services.Base;
using Odin.Services.Certificate;
using Odin.Services.Configuration;
using Odin.Services.Configuration.VersionUpgrade;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Registry.PayloadMove;
using Odin.Services.Registry.Registration;
using Odin.Services.Tenant.Container;
using StackExchange.Redis;

namespace Odin.Services.Registry;

/// <summary>
/// Reads identities from the file system using a convention
/// </summary>
public class FileSystemIdentityRegistry : IIdentityRegistry
{
    public string RegistrationRoot { get; private set; }
    public string PayloadRoot { get; private set; }

    private readonly ILogger<FileSystemIdentityRegistry> _logger;
    private readonly ConcurrentDictionary<Guid, IdentityRegistration> _cache;
    private const string RegistryVersionKey = "registry-version";
    private readonly Guid _nodeId = Guid.NewGuid();
    private long _localVersion;
    // Guards every mutation of _trie/_cache and the registration objects they hold: writers,
    // the initial load and reconcile. Without it a reconcile could copy a not-yet-committed row
    // back over a field a writer set in memory a moment earlier.
    private readonly SemaphoreSlim _registryLock = new(1, 1);
    // Serializes starting and stopping one identity's background services
    private readonly KeyedAsyncLock _backgroundServiceGate = new();
    private IPubSubSubscription _registryChangeSubscription;
    private readonly Trie<IdentityRegistration> _trie;
    private readonly ICertificateService _certificateService;
    private readonly ISystemHttpClient _systemHttpClient;
    private readonly IMultiTenantContainer _serviceProvider;
    private readonly Func<ContainerBuilder, IdentityRegistration, OdinConfiguration, ContainerBuilder> _tenantContainerBuilder;
    private readonly OdinConfiguration _config;

    public FileSystemIdentityRegistry(
        ILogger<FileSystemIdentityRegistry> logger,
        ICertificateService certificateService,
        ISystemHttpClient systemHttpClient,
        IMultiTenantContainer serviceProvider,
        Func<ContainerBuilder, IdentityRegistration, OdinConfiguration, ContainerBuilder> tenantContainerBuilder,
        OdinConfiguration config
    )
    {
        var tenantDataRootPath = config.Host.TenantDataRootPath;
        RegistrationRoot = Path.Combine(tenantDataRootPath, TenantPathManager.RegistrationsFolder);
        PayloadRoot = Path.Combine(tenantDataRootPath, TenantPathManager.PayloadsFolder);

        _cache = new ConcurrentDictionary<Guid, IdentityRegistration>();
        _trie = new Trie<IdentityRegistration>();
        _logger = logger;
        _certificateService = certificateService;
        _systemHttpClient = systemHttpClient;
        _serviceProvider = serviceProvider;
        _tenantContainerBuilder = tenantContainerBuilder;
        _config = config;
    }

    public Guid? ResolveId(string domain)
    {
        var reg = _trie.LookupExactName(domain);
        return reg?.Id;
    }

    public IdentityRegistration ResolveIdentityRegistration(string domain, out string prefix)
    {
        if (string.IsNullOrEmpty(domain))
        {
            prefix = "";
            return null;
        }

        var (reg, pre) = _trie.LookupName(domain);

        prefix = pre;
        if (reg == null)
        {
            return null;
        }

        if (string.IsNullOrEmpty(prefix) || DnsConfigurationSet.WellknownPrefixes.Contains(prefix))
        {
            return reg;
        }

        // Optional prefixes resolve only while their feature is on - also load-bearing for
        // TLS: SNI certificate selection goes through this lookup (Program.cs)
        if (_config.Email.TenantMail.Enabled && DnsConfigurationSet.OptionalPrefixes.Contains(prefix))
        {
            return reg;
        }

        return null;
    }


    public TenantContext CreateTenantContext(string domain, bool updateFileSystem = false)
    {
        var idReg = this.ResolveIdentityRegistration(domain, out _);
        return this.CreateTenantContext(idReg, updateFileSystem);
    }

    public TenantContext CreateTenantContext(IdentityRegistration idReg, bool updateFileSystem = false)
    {
        var isPreconfigured = _config.Development.PreconfiguredDomains.Any(d => d.Equals(idReg.PrimaryDomainName,
            StringComparison.InvariantCultureIgnoreCase));

        var tenantPathManager = new TenantPathManager(_config, idReg.Id);

        if (updateFileSystem)
        {
            tenantPathManager.CreateDirectories();
        }

        var tc = new TenantContext(
            idReg.Id,
            (OdinId)idReg.PrimaryDomainName,
            tenantPathManager,
            idReg.FirstRunToken,
            isPreconfigured,
            idReg.MarkedForDeletionDate,
            idReg.Email,
            // Set with the plan; changing it re-creates this (CacheIdentityAsync)
            idReg.EnablePublicWebPresence);

        return tc;
    }

    public Task<bool> IsIdentityRegistered(string domain)
    {
        return Task.FromResult(_trie.LookupExactName(domain) != null);
    }

    public async Task<bool> CanAddNewRegistration(string domain)
    {
        if (!_trie.IsDomainUniqueInHierarchy(domain))
        {
            return false;
        }
        var registration = await GetAsync(domain);
        return registration == null;
    }

    public async Task<Guid> AddRegistration(IdentityRegistrationRequest request)
    {
        var registration = new IdentityRegistration()
        {
            Id = request.Id ?? Guid.NewGuid(),
            Email = request.Email,
            PlanId = request.PlanId,
            QuotaBytes = request.QuotaBytes,
            EmailEnabled = request.EmailEnabled,
            EmailAliasLimit = request.EmailAliasLimit,
            PrimaryDomainName = request.OdinId,
            IsCertificateManaged = request.IsCertificateManaged,
            EnablePublicWebPresence = request.EnablePublicWebPresence,
            Invitation = request.Invitation,
            FirstRunToken = Guid.NewGuid()
        };

        // Create directories
        var tenantPathManager = new TenantPathManager(_config, registration.Id);
        tenantPathManager.CreateDirectories();

        // Create database on isolated scope
        _logger.LogInformation("Migrating database for {database}", registration.PrimaryDomainName);
        await using var scope = GetOrCreateMultiTenantScope(registration)
            .BeginLifetimeScope($"AddRegistration:{registration.PrimaryDomainName}");
        var identityDatabase = scope.Resolve<IdentityDatabase>();
        await identityDatabase.MigrateDatabaseAsync();

        long version;
        await _registryLock.WaitAsync();
        try
        {
            version = await SaveRegistrationInternal(registration);
        }
        finally
        {
            _registryLock.Release();
        }

        // Announce as soon as the row is committed, not after the certificate. Every other node
        // is blind to this identity until it hears this, and the certificate step can be routed
        // to any of them - the sign-up page's readiness poll goes through the load balancer, and
        // so did InitializeCertificate until it went local. Announcing last held that blindness
        // across the whole certificate wait: up to its 90 s deadline whenever the balancer
        // routed to another node. A peer builds the tenant from the row itself; nothing below
        // this line is anything it needs.
        await AnnounceAsync(version, registration.PrimaryDomainName);

        if (request.OptionalCertificatePemContent == null)
        {
            await InitializeCertificate(request.OdinId);
        }
        else
        {
            //optionally, let an ssl certificate be provided 
            await _certificateService.PutCertificateAsync(
                request.OdinId.DomainName,
                new KeysAndCertificates
                {
                    CertificatesPem = request.OptionalCertificatePemContent.Certificate,
                    PrivateKeyPem = request.OptionalCertificatePemContent.PrivateKey,
                });
        }

        await CacheCertificateAsync(registration);
        await InitializeOdinContextCache(registration);
        await EnsureBackgroundServicesMatchStatusAsync(registration.Id);

        return registration.FirstRunToken.GetValueOrDefault();
    }

    public async Task DeleteRegistration(string domain)
    {
        var registration = await GetAsync(domain);

        if (null != registration)
        {
            // Deleting purges the payloads, which a target may still be pulling after a move
            await using (var guardScope = _serviceProvider.BeginLifetimeScope($"DeleteRegistrationGuard:{registration.PrimaryDomainName}"))
            {
                if (await guardScope.Resolve<PayloadMoveSource>().IsTransferPendingAsync(registration.Id))
                {
                    throw new OdinClientException(
                        $"{domain} was exported and its payloads have not all reached the target yet; " +
                        "it can be deleted once the target reports the transfer complete");
                }
            }

            // PostgreSQL keeps every identity's rows in one shared database, so deleting the tenant folder below does
            // not remove them (#1792). Purged first, while the registration exists: if it fails, the delete fails
            // and can be retried, instead of leaving rows behind that nothing knows the id of.
            if (_config.Database.Type == DatabaseType.Postgres)
            {
                await using var tenantScope = GetOrCreateMultiTenantScope(registration)
                    .BeginLifetimeScope($"PurgeIdentity:{registration.PrimaryDomainName}");
                var identityDatabase = tenantScope.Resolve<IdentityDatabase>();
                await identityDatabase.DeleteRowsForIdentityAsync(registration.Id);
                var remaining = await identityDatabase.CountRowsForIdentityAsync(registration.Id);
                if (remaining > 0)
                {
                    throw new OdinSystemException(
                        $"Deleting identity {registration.Id} left {remaining} rows in the identity database");
                }
            }

            long version;
            await _registryLock.WaitAsync();
            try
            {
                version = await DeleteRegistrationLocked(registration);
            }
            finally
            {
                _registryLock.Release();
            }

            await AnnounceAsync(version, registration.PrimaryDomainName);

            // Storage last, outside the lock: rows are gone and no node routes to the tenant, so
            // nothing can reach this, and a large S3 wipe must not stall every other registry write.
            var tenantRoot = Path.Combine(RegistrationRoot, registration.Id.ToString());
            if (Directory.Exists(tenantRoot))
            {
                Directory.Delete(tenantRoot, true);
            }

            await DeletePayloads(registration);
        }
    }

    // Rows first, then forget: the order every other node observes. Forgetting first would, if the
    // commit then failed, leave this node without a tenant that is still in the database, with no
    // announcement to repair it, and let a retried delete find nothing and report success.
    private async Task<long> DeleteRegistrationLocked(IdentityRegistration registration)
    {
        long version;
        await using (var scope = _serviceProvider.BeginLifetimeScope($"DeleteRegistration:{registration.PrimaryDomainName}"))
        {
            var systemDatabase = scope.Resolve<SystemDatabase>();
            version = await CommitRegistryChangeLockedAsync(systemDatabase, registration.Id, async () =>
            {
                await systemDatabase.Registrations.DeleteAsync(registration.Id);
                await systemDatabase.Certificates.DeleteAsync(new OdinId(registration.PrimaryDomainName));
            });
        }

        // ForgetLocallyAsync is the same step a remote node performs on this delete, which keeps
        // the local and remote paths from drifting apart.
        await ForgetLocallyAsync(registration);
        return version;
    }

    // Copy registration and payloads
    public async Task<string> CopyRegistration(string domain, string targetRootPath)
    {
        var registration = await GetAsync(domain);
        if (registration == null)
        {
            return "";
        }

        // SEB:TODO update for S3 payloads
        if (_config.S3Payload.Enabled)
        {
            throw new OdinSystemException("Copying registrations with S3 payloads is not supported yet.");
        }

        // Pause for the copy: new requests get a 503 and this node stops the identity's background
        // services; other nodes follow once they apply the change. An already disabled one is left as it is.
        // This copies straight away rather than waiting for in-flight requests to finish (see
        // TenantStatus.Paused), so a write already under way when the pause lands can still reach the copy.
        var previous = registration.StatusState;
        UnixTimeUtc? pausedForCopyAt = null;
        if (registration.Status is TenantStatus.Active or TenantStatus.OutOfQuota)
        {
            await SetStatusAsync(domain, TenantStatus.Paused);
            pausedForCopyAt = registration.StatusChangedAt;
        }

        var copied = false;
        try
        {
            var targetPath = Path.Combine(targetRootPath, domain);
            if (Directory.Exists(targetPath))
            {
                throw new OdinClientException($"Path {targetPath} already exists");
            }

            var registrationId = registration.Id.ToString();
            var targetRegistrationsPath = Path.Combine(targetPath, TenantPathManager.RegistrationsFolder, registrationId);
            Directory.CreateDirectory(targetRegistrationsPath);

            _logger.LogInformation("Copying {domain} registration to {targetRegistrationsPath}", domain, targetRegistrationsPath);
            var source = new DirectoryInfo(Path.Combine(RegistrationRoot, registrationId));
            await Task.Run(() => source.CopyTo(targetRegistrationsPath));

            var targetPayloadsPath = Path.Combine(targetPath, TenantPathManager.PayloadsFolder);
            Directory.CreateDirectory(targetPayloadsPath);

            var shards = Directory.GetDirectories(PayloadRoot);
            foreach (var shard in shards)
            {
                var payloadSourcePath = Path.Combine(shard, registrationId);
                var payloadTargetPath = Path.Combine(targetPayloadsPath, Path.GetFileName(shard), registrationId);
                if (Directory.Exists(payloadSourcePath))
                {
                    _logger.LogInformation("Copying {domain} shard to {payloadTargetPath}", domain, payloadTargetPath);
                    source = new DirectoryInfo(Path.Combine(payloadSourcePath));
                    await Task.Run(() => source.CopyTo(payloadTargetPath));
                }
            }

            copied = true;
            return targetPath;
        }
        finally
        {
            await RestoreStatusAfterCopyAsync(domain, pausedForCopyAt, previous, throwOnFailure: copied);
        }
    }

    private async Task RestoreStatusAfterCopyAsync(string domain, UnixTimeUtc? pausedForCopyAt, TenantStatusState previous, bool throwOnFailure)
    {
        if (pausedForCopyAt == null)
        {
            return;
        }

        try
        {
            // Only undo our own pause, recognised by its timestamp and checked under the registry lock:
            // any status set during the copy, including pausing again, records a new timestamp and stays
            await SetStatusCoreAsync(domain, previous.Status, previous.DisabledReason,
                precondition: r => r.Status == TenantStatus.Paused && r.StatusChangedAt == pausedForCopyAt);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not restore {domain} to {status} after copying; it stays paused: {error}",
                domain, previous.Status, e.Message);

            // A failed copy's own exception is already on its way out; don't replace it
            if (throwOnFailure)
            {
                throw;
            }
        }
    }

    public async Task MarkRegistrationComplete(Guid firstRunToken)
    {
        long version;
        string domain;
        await _registryLock.WaitAsync();
        try
        {
            var registration = GetByFirstRunToken(firstRunToken);
            domain = registration.PrimaryDomainName;
            registration.FirstRunToken = null;
            version = await this.SaveRegistrationInternal(registration);
        }
        finally
        {
            _registryLock.Release();
        }

        await AnnounceAsync(version, domain);
    }

    public Task AssetValidFirstRunToken(Guid firstRunToken, IOdinContext odinContext)
    {
        var registration = GetByFirstRunToken(firstRunToken);
        if ((OdinId)registration.PrimaryDomainName != odinContext.Tenant)
        {
            throw new OdinSecurityException("Invalid first run token");
        }
        
        return Task.CompletedTask;
    }
    
    public async Task<RegistrationStatus> GetRegistrationStatus(Guid firstRunToken)
    {
        var registration = GetByFirstRunToken(firstRunToken);

        if (null == registration)
        {
            return RegistrationStatus.Unknown;
        }

        //the other option here is to load the certs via the registry, which i dont like
        var svc = _systemHttpClient.CreateHttps<ICertificateStatusHttpClient>((OdinId)registration.PrimaryDomainName);
        try
        {
            var certsValidResponse = await svc.VerifyCertificatesValid();
            if (certsValidResponse.IsSuccessStatusCode)
            {
                if (certsValidResponse.Content)
                {
                    return RegistrationStatus.ReadyForPassword;
                }
                else
                {
                    return RegistrationStatus.AwaitingCertificate;
                }
            }
        }
        catch (System.Net.Http.HttpRequestException)
        {
            //hre.HResult == -2146232800
            return RegistrationStatus.AwaitingCertificate;
        }
        catch (Exception)
        {
            return RegistrationStatus.Unknown;
        }

        //TODO: Log system error here?

        return RegistrationStatus.Unknown;
    }

    /// <summary>
    /// For identity-import, which writes the registration row itself inside its own transaction on
    /// <paramref name="systemDatabase"/>: marks it paused as of now and bumps the registry version in that
    /// same transaction, so every running node's catch-up loads the identity, paused, once it commits.
    /// </summary>
    public static async Task MarkImportedRegistrationPausedAsync(SystemDatabase systemDatabase, Guid identityId)
    {
        var record = await systemDatabase.Registrations.GetAsync(identityId)
                     ?? throw new InvalidOperationException($"There is no registration for identity {identityId}");
        var state = new TenantStatusState(TenantStatus.Paused, null, UnixTimeUtc.Now());
        // Superseded by the status in json; written as a mirror for nodes on older versions
        record.disabled = state.Status == TenantStatus.Disabled;
        record.json = RegistrationJsonMapper.WithStatus(record.json, state);
        await systemDatabase.Registrations.UpdateAsync(record);
        await systemDatabase.Settings.BumpMonotonicAsync(RegistryVersionKey);
    }

    private async Task<long> SaveRegistrationInternal(IdentityRegistration registration)
    {
        await using var scope = GetOrCreateMultiTenantScope(registration)
            .BeginLifetimeScope($"SaveRegistration:{registration.PrimaryDomainName}");

        var systemDatabase = scope.Resolve<SystemDatabase>();
        var record = new RegistrationsRecord
        {
            identityId = registration.Id,
            primaryDomainName = registration.PrimaryDomainName.ToLower(),
            email = registration.Email?.ToLower(),
            firstRunToken = registration.FirstRunToken?.ToString(),
            // Superseded by the status in json; written as a mirror for nodes on older versions
            disabled = registration.Status == TenantStatus.Disabled,
            markedForDeletionDate = registration.MarkedForDeletionDate,
            // Null for no plan. What a plan gives is EnablePublicWebPresence, and the rest in json.
            planId = registration.PlanId,
            enablePublicWebPresence = registration.EnablePublicWebPresence,
            json = RegistrationJsonMapper.ToJson(registration)
        };
        var version = await CommitRegistryChangeLockedAsync(systemDatabase, registration.Id,
            () => systemDatabase.Registrations.UpsertAsync(record));

        // What is cached is what the row says, as on every other node and after a restart: the upsert returns the
        // row's creation time, and the record normalises the email and plan. Without this, the node that created
        // an identity reported no Created for it until it restarted (#1863).
        CopyFields(registration, record);

        _logger.LogInformation("Wrote registration record for [{registrationId}] at registry version {version}",
            registration.Id, version);
        await CacheIdentityAsync(registration);
        return version;
    }

    public Task<PagedResult<IdentityRegistration>> GetList(PageOptions pageOptions = null)
    {
        var list = _cache.Values.ToList();
        return Task.FromResult(new PagedResult<IdentityRegistration>(PageOptions.All, 1, list));
    }
    
    public Task<List<IdentityRegistration>> GetTenants()
    {
        var list = _cache.Values.ToList();
        return Task.FromResult(list);
    }

    public Task<IdentityRegistration> GetAsync(string domain)
    {
        var reg = _trie.LookupExactName(domain);
        return Task.FromResult(reg);
    }

    public Task<TenantStatusState> SetStatusAsync(string domain, TenantStatus status, DisabledReason? reason = null)
    {
        return SetStatusCoreAsync(domain, status, reason, precondition: null);
    }

    public Task<TenantStatusState> UnlockMovedAsync(string domain)
    {
        return SetStatusCoreAsync(domain, TenantStatus.Paused, null, precondition: null, unlockMoved: true);
    }

    public Task<TenantStatusState> ResumeAsync(string domain)
    {
        return SetStatusCoreAsync(domain, TenantStatus.Active, null, precondition: null, resume: true);
    }

    /// <summary>
    /// Sets the status. Setting the current status again still records a new <see cref="IdentityRegistration.StatusChangedAt"/>,
    /// which is how a deliberate re-pause is told apart from an earlier pause (see <see cref="CopyRegistration"/>).
    /// </summary>
    /// <param name="precondition">Checked under the registry lock; when it fails nothing changes and the current state is returned</param>
    private async Task<TenantStatusState> SetStatusCoreAsync(string domain, TenantStatus status, DisabledReason? reason,
        Func<IdentityRegistration, bool> precondition, bool unlockMoved = false, bool resume = false)
    {
        reason = TenantStatusRules.NormalizeReason(status, reason);

        TenantStatusState previous;
        IdentityRegistration reg;
        long? version = null;
        ExceptionDispatchInfo saveError = null;
        var committed = false;
        await _registryLock.WaitAsync();
        try
        {
            reg = _trie.LookupExactName(domain);
            if (reg == null)
            {
                return null;
            }

            previous = reg.StatusState;
            if (precondition != null && !precondition(reg))
            {
                return previous;
            }

            TenantStatusRules.Validate(reg.Status, reg.DisabledReason, status, reason, unlockMoved, resume);

            reg.Status = status;
            reg.DisabledReason = reason;
            reg.StatusChangedAt = UnixTimeUtc.Now();
            var versionBefore = Volatile.Read(ref _localVersion);
            try
            {
                version = await SaveRegistrationInternal(reg);
            }
            catch (Exception e)
            {
                saveError = ExceptionDispatchInfo.Capture(e);

                // The trie holds this object, and the save can fail before or after its commit. A raised
                // local version proves the commit; otherwise ask the database.
                committed = Volatile.Read(ref _localVersion) > versionBefore ||
                            await RefreshStatusFromDatabaseAsync(reg, previous, e);
            }

            if (saveError == null && unlockMoved)
            {
                _logger.LogWarning("Moved identity {domain} unlocked to {status} by an operator: it may serve again from this host",
                    domain, status);
            }
            else if (saveError == null)
            {
                _logger.LogInformation("Status of {domain} set to {status} (reason: {reason}), was {previous}",
                    domain, status, reason, previous.Status);
            }
        }
        finally
        {
            _registryLock.Release();
        }

        if (saveError != null)
        {
            if (committed)
            {
                // A step after the commit failed: other nodes and this node's background services must
                // still follow the committed status, even though the caller gets the error
                await AnnounceCommittedChangeAfterFailureAsync(reg);
            }

            saveError.Throw();
        }

        await AnnounceAsync(version, domain);

        // Outside the registry lock: stopping waits for in-flight work, which must not stall other registry writes
        await EnsureBackgroundServicesMatchStatusAsync(reg.Id);

        return previous;
    }

    public async Task<bool?> SetPublicWebPresenceAsync(string domain, bool enabled)
    {
        var (found, previous) = await SetRegistrationFieldAsync(domain,
            reg => reg.EnablePublicWebPresence, (reg, value) => reg.EnablePublicWebPresence = value, _ => enabled);
        return found ? previous : null;
    }

    public async Task<PlanSetting> SetPlanAsync(string domain, string planId, long? quotaBytes, bool? publicWebPresence,
        bool? emailEnabled, int? emailAliasLimit)
    {
        // The quota guard, the public web presence and the mail status read the in-memory registration, so other nodes
        // apply the new plan as soon as they have applied the announcement
        var (found, previous) = await SetRegistrationFieldAsync(domain,
            reg => new PlanSetting(reg.PlanId, reg.QuotaBytes, reg.EnablePublicWebPresence, reg.EmailEnabled, reg.EmailAliasLimit),
            (reg, value) =>
            {
                reg.PlanId = value.PlanId;
                reg.QuotaBytes = value.QuotaBytes;
                reg.EnablePublicWebPresence = value.EnablePublicWebPresence;
                reg.EmailEnabled = value.EmailEnabled;
                reg.EmailAliasLimit = value.EmailAliasLimit;
            },
            reg => new PlanSetting(planId, quotaBytes ?? reg.QuotaBytes, publicWebPresence ?? reg.EnablePublicWebPresence,
                emailEnabled ?? reg.EmailEnabled, emailAliasLimit ?? reg.EmailAliasLimit));
        return found ? previous : null;
    }

    // Sets a field of a registration (the value may depend on the registration as it is), saving and announcing only
    // if it changed. Found is false for an unknown domain.
    private async Task<(bool Found, T Previous)> SetRegistrationFieldAsync<T>(
        string domain, Func<IdentityRegistration, T> get, Action<IdentityRegistration, T> set,
        Func<IdentityRegistration, T> valueFor)
    {
        var found = false;
        T previous = default;
        long? version = null;
        await _registryLock.WaitAsync();
        try
        {
            var reg = _trie.LookupExactName(domain);
            if (reg != null)
            {
                found = true;
                previous = get(reg);
                var value = valueFor(reg);
                if (!EqualityComparer<T>.Default.Equals(previous, value))
                {
                    set(reg, value);
                    version = await SaveRegistrationInternal(reg);
                }
            }
        }
        finally
        {
            _registryLock.Release();
        }

        await AnnounceAsync(version, domain);
        return (found, previous);
    }

    public async Task<UnixTimeUtc> MarkForDeletionAsync(string domain)
    {
        UnixTimeUtc markedDate;
        long version;
        await _registryLock.WaitAsync();
        try
        {
            var reg = _trie.LookupExactName(domain);
            if (reg == null)
            {
                throw new OdinClientException("Invalid domain");
            }

            markedDate = UnixTimeUtc.Now();
            reg.MarkedForDeletionDate = markedDate;
            version = await SaveRegistrationInternal(reg);
        }
        finally
        {
            _registryLock.Release();
        }

        await AnnounceAsync(version, domain);
        return markedDate.AddDays(_config.Registry.DaysUntilAccountDeletion);
    }

    public async Task UnmarkForDeletionAsync(string domain)
    {
        long version;
        await _registryLock.WaitAsync();
        try
        {
            var reg = _trie.LookupExactName(domain);
            if (reg == null)
            {
                throw new OdinClientException("Invalid domain");
            }

            reg.MarkedForDeletionDate = null;
            version = await SaveRegistrationInternal(reg);
        }
        finally
        {
            _registryLock.Release();
        }

        await AnnounceAsync(version, domain);
    }

    public async Task LoadRegistrations()
    {
        Directory.CreateDirectory(RegistrationRoot);
        if (!_config.S3Payload.Enabled)
        {
            Directory.CreateDirectory(PayloadRoot);
        }

        // Under the registry lock so an announcement arriving mid-load queues behind it instead
        // of reconciling against a half-built registry; it then finds the version above ours and
        // reconciles after, which is the "dropped or reconciled after" guarantee.
        await _registryLock.WaitAsync();
        try
        {
            await using var systemScope = _serviceProvider.BeginLifetimeScope();
            var systemDatabase = systemScope.Resolve<SystemDatabase>();

            // Version before rows: a change landing between the two reads then has a version above
            // ours and its announcement triggers a reconcile, whereas rows-then-version could record a
            // version newer than the rows we hold and silently skip that change.
            var version = await ReadRegistryVersionAsync(systemDatabase);
            var registrations = await systemDatabase.Registrations.GetAllAsync();

            // On PostgreSQL every tenant shares one identity schema version, so a database migrated by
            // newer software fails every tenant the same way. Refuse to start instead of logging it once
            // per tenant and serving nothing (#1701). On SQLite each tenant has its own database, so a
            // skewed one is a per-tenant fault and stays in the per-tenant catch below.
            if (_config.Database.Type == DatabaseType.Postgres && registrations.Count > 0)
            {
                await using var identitySchemaScope = _serviceProvider.BeginLifetimeScope(cb =>
                    cb.AddPgsqlIdentityDatabaseServices(Guid.Empty, _config.Database.ConnectionString));
                await identitySchemaScope.Resolve<IdentityMigrator>().EnsureNotNewerThanSoftwareAsync();
            }

            int loaded = 0, alreadyLoaded = 0, failed = 0;
            foreach (var registrationRecord in registrations)
            {
                // A reconcile that queued behind an early announcement may already have loaded it.
                if (_cache.ContainsKey(registrationRecord.identityId))
                {
                    alreadyLoaded++;
                    continue;
                }

                if (await LoadRegistrationRecordAsync(registrationRecord))
                {
                    loaded++;
                }
                else
                {
                    failed++;
                }
            }

            // Only claim the version if every tenant actually came up; otherwise the next
            // catch-up (or announcement, or reconnect) retries the ones that failed.
            if (failed == 0)
            {
                RaiseLocalVersion(version);
            }

            // Each failure logs its own error; this line is the aggregate, so a host serving nothing says so (#1701).
            _logger.Log(LoadSummaryLevel(loaded, alreadyLoaded, failed),
                "Registry loaded at version {version}: {loaded} loaded, {alreadyLoaded} already loaded, {failed} failed " +
                "of {total} registrations", version, loaded, alreadyLoaded, failed, registrations.Count);
        }
        finally
        {
            _registryLock.Release();
        }
    }

    /// <summary>
    /// The level of the load summary: Error when registrations exist and none is serving, Warning when some failed.
    /// </summary>
    internal static LogLevel LoadSummaryLevel(int loaded, int alreadyLoaded, int failed)
    {
        if (failed == 0)
        {
            return LogLevel.Information;
        }

        return loaded + alreadyLoaded == 0 ? LogLevel.Error : LogLevel.Warning;
    }

    /// <summary>
    /// Brings one registration fully into this node: directories, database migration, tenant scope,
    /// caches and background services. Used both by the initial load and when another node tells us
    /// about a registration this node has never seen.
    /// </summary>
    private async Task<bool> LoadRegistrationRecordAsync(RegistrationsRecord registrationRecord)
    {
        try
        {
            var identityId = registrationRecord.identityId.ToString();
            var registrationPath = Path.Combine(RegistrationRoot, identityId);

            // Scalability: ensure the registration directory exists on all hosts
            Directory.CreateDirectory(registrationPath);

            var registration = new IdentityRegistration { Id = registrationRecord.identityId };
            CopyFields(registration, registrationRecord);

            var tenantPathManger = new TenantPathManager(_config, registration.Id);
            tenantPathManger.CreateDirectories();

            // Sanity: create database if missing (can be necessary when switching dev from sqlite to postgres)
            _logger.LogInformation("Migrating database for {database}", registration.PrimaryDomainName);
            await using var tenantScope = GetOrCreateMultiTenantScope(registration)
                .BeginLifetimeScope($"LoadRegistrations:{registration.PrimaryDomainName}");
            var identityDatabase = tenantScope.Resolve<IdentityDatabase>();
            await identityDatabase.MigrateDatabaseAsync();

            var (requiresUpgrade, tenantVersion, _) = await tenantScope.Resolve<VersionUpgradeScheduler>().RunsAtOwnerLoginAsync();
            if (requiresUpgrade)
            {
                _logger.LogDebug("{tenant} is on data-release-version {currentVersion}; latest version is {latestVersion}",
                    registration.PrimaryDomainName,
                    tenantVersion,
                    Version.DataVersionNumber);
            }
            else
            {
                _logger.LogDebug("{tenant} is on data version v{currentVersion}, with no upgrade to attempt now (latest v{latestVersion})",
                    registration.PrimaryDomainName,
                    tenantVersion,
                    Version.DataVersionNumber);
            }

            _logger.LogInformation("Loaded Identity {identity} ({id})", registration.PrimaryDomainName, registration.Id);
            await CacheIdentityAsync(registration);

            await CacheCertificateAsync(registration);
            await InitializeOdinContextCache(registration);

            // A paused or disabled identity loads without its background services
            await EnsureBackgroundServicesMatchStatusAsync(registration.Id);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error loading registration {id}: {error}", registrationRecord.identityId, e.Message);
            return false;
        }

        return true;
    }

    #region cross-node registry coherence

    /// <summary>
    /// Every registry write goes through here so the ordering that cross-node coherence depends on
    /// cannot drift: the version is bumped inside the write's transaction, and announced only after
    /// it committed.
    /// </summary>
    /// <summary>
    /// Runs a registry write under the caller-held registry lock. The version bump is atomic with
    /// the write and reports the value it advanced from; if that is above this node's local
    /// version, another node's change landed here unapplied, so the rows are reconciled first,
    /// under the lock we already hold, before the new version is claimed and announced.
    /// </summary>
    private async Task<long> CommitRegistryChangeLockedAsync(SystemDatabase systemDatabase, Guid writingIdentityId, Func<Task> mutate)
    {
        long previous;
        long version;
        await using (var tx = await systemDatabase.BeginStackedTransactionAsync())
        {
            await mutate();
            (previous, version) = await systemDatabase.Settings.BumpMonotonicAsync(RegistryVersionKey);
            tx.Commit();
        }

        if (previous > Volatile.Read(ref _localVersion))
        {
            // The identity this commit writes is excluded: its caller is still bringing it up, and
            // loading it here would start its background services a second time.
            _logger.LogInformation("Registry was behind at write time (database {previous}, local {local}); reconciling before announcing",
                previous, Volatile.Read(ref _localVersion));
            await ReconcileLockedAsync(previous, excludeIdentityId: writingIdentityId);
        }

        RaiseLocalVersion(version);
        return version;
    }

    /// <summary>
    /// Starts listening for registry version announcements from other nodes, and re-checks the
    /// version whenever the Redis connection is restored. Call before <see cref="LoadRegistrations"/>:
    /// an announcement arriving mid-load is either at or below the version load reads, and dropped,
    /// or above it, and reconciled after, so the ordering alone closes the startup window.
    /// </summary>
    public async Task SubscribeToRegistryChangesAsync()
    {
        if (_registryChangeSubscription != null)
        {
            return;
        }

        var pubSub = _serviceProvider.Resolve<ISystemPubSub>();
        _registryChangeSubscription = await pubSub.SubscribeAsync(RegistryChangeMessage.Channel, OnRegistryVersionAnnouncedAsync);

        if (_config.Redis.Enabled)
        {
            // Pub/sub has no replay: anything announced while this connection was down is gone.
            // The version row says whether we missed something, so re-check it the moment we are
            // back rather than waiting for the next CatchUpAsync.
            _serviceProvider.Resolve<IConnectionMultiplexer>().ConnectionRestored += OnRedisConnectionRestored;
        }

        _logger.LogInformation("Registry subscribed to {channel}", RegistryChangeMessage.Channel);
    }

    private void OnRedisConnectionRestored(object sender, ConnectionFailedEventArgs e)
    {
        // Fires once per physical connection; only the subscription connection carries announcements.
        if (e.ConnectionType != ConnectionType.Subscription)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ReconcileWithDatabaseAsync(null, "redis connection restored");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Registry re-check after redis reconnect failed: {error}", ex.Message);
            }
        });
    }

    /// <inheritdoc/>
    public Task CatchUpAsync()
    {
        return ReconcileWithDatabaseAsync(null, "periodic catch-up");
    }

    private async Task OnRegistryVersionAnnouncedAsync(JsonEnvelope envelope)
    {
        try
        {
            if (envelope.DeserializeMessage() is not RegistryChangeMessage message || message.OriginNodeId == _nodeId)
            {
                return;
            }

            if (message.Version <= Volatile.Read(ref _localVersion))
            {
                return;
            }

            await ReconcileWithDatabaseAsync(message.Version, $"version {message.Version} announced");
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error handling registry version announcement: {error}", e.Message);
        }
    }

    private async Task PublishRegistryVersionAsync(long version, string primaryDomain)
    {
        var pubSub = _serviceProvider.Resolve<ISystemPubSub>();
        var envelope = JsonEnvelope.Create(new RegistryChangeMessage { Version = version, OriginNodeId = _nodeId });

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await pubSub.PublishAsync(RegistryChangeMessage.Channel, envelope);
                return;
            }
            catch (Exception e) when (attempt < 3)
            {
                _logger.LogWarning(e, "Publishing registry version {version} failed (attempt {attempt}): {error}",
                    version, attempt, e.Message);
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt));
            }
            catch (Exception e)
            {
                // The change is committed and applied here; other nodes pick it up on their next
                // CatchUpAsync instead of straight away, so it has to be findable in the logs.
                _logger.LogError(e,
                    "Could not publish registry version {version} after {domain} changed; other nodes stay stale " +
                    "until their next periodic catch-up: {error}",
                    version, primaryDomain, e.Message);
                return;
            }
        }
    }


    /// <summary>
    /// Brings the in-memory registry up to the database if the database is known (or suspected)
    /// to be past <paramref name="floor"/>. Announcements pass the version they carry; a redis
    /// reconnect or the periodic catch-up passes nothing and lets the database say. The floor is checked again once the
    /// lock is held, before any scope or query, so a burst of announcements collapses into one
    /// pass and the rest return without touching the database.
    /// </summary>
    private async Task ReconcileWithDatabaseAsync(long? floor, string reason)
    {
        await _registryLock.WaitAsync();
        try
        {
            if (floor.HasValue && floor.Value <= Volatile.Read(ref _localVersion))
            {
                return;
            }

            long version;
            await using (var scope = _serviceProvider.BeginLifetimeScope("RegistryReconcile"))
            {
                version = await ReadRegistryVersionAsync(scope.Resolve<SystemDatabase>());
            }

            if (version <= Volatile.Read(ref _localVersion))
            {
                return;
            }

            _logger.LogInformation("Registry is behind after {reason}: database version {version}, local {local}; reconciling",
                reason, version, Volatile.Read(ref _localVersion));
            await ReconcileLockedAsync(version);
        }
        finally
        {
            _registryLock.Release();
        }
    }

    // Caller holds _registryLock. Reads rows and applies them; raises the local version only if
    // every tenant that needed loading came up, so a failed one is retried on the next trigger.
    private async Task ReconcileLockedAsync(long version, Guid? excludeIdentityId = null)
    {
        List<RegistrationsRecord> records;
        await using (var scope = _serviceProvider.BeginLifetimeScope("RegistryReconcile"))
        {
            records = await scope.Resolve<SystemDatabase>().Registrations.GetAllAsync();
        }

        var added = 0;
        var allLoaded = true;
        foreach (var record in records)
        {
            if (record.identityId == excludeIdentityId)
            {
                continue;
            }

            var known = _cache.GetValueOrDefault(record.identityId);
            if (known == null)
            {
                _logger.LogInformation("Reconciliation is adding {domain}", record.primaryDomainName);
                allLoaded &= await LoadRegistrationRecordAsync(record);
                added++;
            }
            else
            {
                // We only get here because the version moved, and the table is small: applying
                // every row costs less than deciding which one changed.
                await ApplyRecordAsync(known, record);
            }
        }

        var unloaded = 0;
        var liveIds = records.Select(r => r.identityId).ToHashSet();
        foreach (var orphan in _cache.Values.Where(r => !liveIds.Contains(r.Id) && r.Id != excludeIdentityId).ToList())
        {
            _logger.LogInformation("Reconciliation is unloading {domain}, which is no longer registered", orphan.PrimaryDomainName);
            try
            {
                await ForgetLocallyAsync(orphan);
                unloaded++;
            }
            catch (Exception e)
            {
                // Keep sweeping: one tenant's scope refusing to dispose must not leave the others routable.
                _logger.LogError(e, "Could not unload {domain}: {error}", orphan.PrimaryDomainName, e.Message);
                allLoaded = false;
            }
        }

        if (allLoaded)
        {
            RaiseLocalVersion(version);
        }

        _logger.LogInformation("Registry reconciled to version {version}: {count} registrations, {added} added, {unloaded} unloaded, complete: {complete}",
            version, records.Count, added, unloaded, allLoaded);
    }

    private async Task AnnounceAsync(long? version, string primaryDomain)
    {
        if (version.HasValue)
        {
            await PublishRegistryVersionAsync(version.Value, primaryDomain);
        }
    }

    /// <summary>
    /// Drops a registration from this node without touching any storage. This is what a node does
    /// when another node deleted the tenant: that node already removed the rows, the registration
    /// directory and the payloads, and repeating it here would delete a second time.
    /// </summary>
    private async Task ForgetLocallyAsync(IdentityRegistration registration)
    {
        _trie.TryRemoveDomain(registration.PrimaryDomainName);
        await UnloadRegistration(registration);
    }

    private void CopyFields(IdentityRegistration target, RegistrationsRecord record)
    {
        target.PrimaryDomainName = record.primaryDomainName;
        target.Email = record.email;
        target.FirstRunToken = string.IsNullOrEmpty(record.firstRunToken) ? null : Guid.Parse(record.firstRunToken);
        target.PlanId = record.planId;
        if (!RegistrationJsonMapper.Apply(target, record.disabled, record.json))
        {
            _logger.LogWarning("Registration {id} has unreadable json; its status was taken from the disabled column", record.identityId);
        }
        target.EnablePublicWebPresence = record.enablePublicWebPresence;
        target.MarkedForDeletionDate = record.markedForDeletionDate;
        target.Created = record.created;
        // LastSeen = record.lastSeen // SEB:TODO
    }

    private async Task ApplyRecordAsync(IdentityRegistration known, RegistrationsRecord record)
    {
        if (!string.Equals(known.PrimaryDomainName, record.primaryDomainName, StringComparison.OrdinalIgnoreCase))
        {
            // The tenant scope, its background services and the certificate cache are all keyed by
            // domain, so a rename is a different tenant to everything but the trie: rebuild it.
            _logger.LogWarning("Registration {id} changed domain {old} -> {new}; reloading", known.Id,
                known.PrimaryDomainName, record.primaryDomainName);
            await ForgetLocallyAsync(known);
            await LoadRegistrationRecordAsync(record);
            return;
        }

        // The trie holds this same object, so the field copy is already visible to lookups.
        var previousStatus = known.Status;
        var previousReason = known.DisabledReason;
        CopyFields(known, record);
        if (known.Status != previousStatus || known.DisabledReason != previousReason)
        {
            // Normal when another node changed it. A node running a version without the json column
            // resets the status to what its disabled flag says on every save, so make that visible.
            var byOldNode = string.IsNullOrEmpty(record.json);
            _logger.Log(byOldNode ? LogLevel.Warning : LogLevel.Information,
                "Status of {domain} changed from {previous} ({previousReason}) to {status} ({reason}) by {who}",
                known.PrimaryDomainName, previousStatus, previousReason, known.Status, known.DisabledReason,
                byOldNode ? "a node running a version without registration json" : "another node");
        }

        // TenantContext is a per-scope singleton with its own copy of FirstRunToken, Email and the
        // public-web-presence flag; the local write path refreshes it in CacheIdentityAsync, and a
        // remote change must too or those readers stay stale here until restart.
        var scope = _serviceProvider.LookupTenantScope(known.PrimaryDomainName);
        scope?.Resolve<TenantContext>().Update(CreateTenantContext(known.PrimaryDomainName));

        // Another node may have paused or resumed this identity. We hold the registry lock here, and
        // stopping waits for in-flight work, so converge in the background instead of stalling the reconcile.
        var identityId = known.Id;
        if (!_config.BackgroundServices.TenantBackgroundServicesEnabled ||
            TenantStatusRules.RunsBackgroundServices(known.Status) == AreBackgroundServicesRunning(identityId))
        {
            return;
        }

        _ = Task.Run(() => ConvergeBackgroundServicesAsync(identityId));
    }

    /// <summary>
    /// Test seam: runs at the start of each attempt in <see cref="ConvergeBackgroundServicesAsync"/>,
    /// so a test can make an attempt fail and prove it is retried.
    /// </summary>
    internal Func<Guid, Task> BeforeAligningBackgroundServices { get; set; }

    /// <summary>
    /// Wait before the first retry of a failed alignment; doubles per attempt up to five minutes.
    /// Settable so a test does not have to wait out the production delay.
    /// </summary>
    internal TimeSpan AlignRetryBaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan AlignRetryMaxDelay = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Aligns this node's background services with a status another node set, and keeps retrying
    /// until that succeeds. A single attempt that failed used to be logged and dropped, leaving this
    /// node wrong until the next status change or a restart: a failed pause kept workers running on a
    /// paused identity, a failed resume left an active one with none.
    /// <para>
    /// It never gives up. A node that cannot honour a pause is exactly what has to stay visible, so
    /// every failure logs an Error, backing off to one attempt every five minutes. Each attempt re-reads
    /// the status under the per-identity gate, so a retry converges on the latest status, not the one
    /// that failed, and two loops for the same identity are harmless: once one succeeds, the other finds
    /// nothing left to do. It ends on success, when the identity is unloaded (the attempt returns
    /// without work), or when the host shuts down.
    /// </para>
    /// </summary>
    private async Task ConvergeBackgroundServicesAsync(Guid identityId)
    {
        var delay = AlignRetryBaseDelay;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (BeforeAligningBackgroundServices != null)
                {
                    await BeforeAligningBackgroundServices(identityId);
                }

                await EnsureBackgroundServicesMatchStatusAsync(identityId);
                if (attempt > 1)
                {
                    _logger.LogInformation("Aligned background services of {id} with its status after {attempt} attempts",
                        identityId, attempt);
                }

                return;
            }
            catch (ObjectDisposedException)
            {
                // The host is shutting down
                return;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Could not align background services of {id} with its status (attempt {attempt}); " +
                                    "retrying in {delay}: {error}", identityId, attempt, delay, e.Message);
            }

            await Task.Delay(delay);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, AlignRetryMaxDelay.Ticks));
        }
    }

    private static async Task<long> ReadRegistryVersionAsync(SystemDatabase systemDatabase)
    {
        var record = await systemDatabase.Settings.GetAsync(RegistryVersionKey);
        return record?.modified.milliseconds ?? 0;
    }

    private void RaiseLocalVersion(long version)
    {
        long current;
        while ((current = Volatile.Read(ref _localVersion)) < version &&
               Interlocked.CompareExchange(ref _localVersion, version, current) != current)
        {
        }
    }

    #endregion

    private async Task CacheIdentityAsync(IdentityRegistration registration)
    {
        // BE VERY CAREFUL NOT TO START ANY DATABASE TRANSACTIONS HERE!!
        //
        // This method is called indirectly from other requests using their own scope, which
        // can conflict with the scope here, causing transaction deadlocks.

        _trie.TryRemoveDomain(registration.PrimaryDomainName);
        _trie.AddDomain(registration.PrimaryDomainName, registration);
        _cache[registration.Id] = registration;

        await using var scope = GetOrCreateMultiTenantScope(registration)
            .BeginLifetimeScope($"CacheIdentity:{registration.PrimaryDomainName}:{Guid.NewGuid()}");

        var tenantContext = scope.Resolve<TenantContext>();
        var tc = CreateTenantContext(registration.PrimaryDomainName);
        tenantContext.Update(tc);

        var tenantConfigService = scope.Resolve<TenantConfigService>();
        await tenantConfigService.InitializeAsync();
    }

    private async Task UnloadRegistration(IdentityRegistration registration)
    {
        // Out of the cache first, so a concurrent EnsureBackgroundServicesMatchStatusAsync finds nothing to start
        _cache.TryRemove(registration.Id, out _);

        using (await _backgroundServiceGate.LockAsync(registration.Id.ToString()))
        {
            await StopBackgroundServices(registration);
        }

        RemoveMultiTenantScope(registration.PrimaryDomainName);
    }

    private IdentityRegistration GetByFirstRunToken(Guid firstRunToken)
    {
        var registration = _cache.Values.SingleOrDefault(reg => reg.FirstRunToken == firstRunToken);
        if (null == registration)
        {
            throw new OdinClientException("Invalid first run token", OdinClientErrorCode.UnknownId);
        }

        return registration;
    }

    // Long enough for an ACME order, which is the thing being waited on
    private static readonly TimeSpan InitializeCertificateTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan InitializeCertificateRetryDelay = TimeSpan.FromSeconds(3);

    private async Task InitializeCertificate(string domain)
    {
        //
        // Registration finishes with a usable identity: this waits until the certificate exists.
        // Issuance happens out of band (see docs/certificate-issuance-locking.md), so each round
        // asks this node's issuer for it and checks the store, which is exactly what the TLS
        // handshake serves from - including a certificate another node obtained.
        //
        // It used to make an HTTPS request to the new domain instead, which went out through DNS
        // and the load balancer. Routed to a node that did not know the identity yet, that
        // request could never succeed, and nothing asked for a certificate until it gave up.
        //
        var deadline = DateTimeOffset.UtcNow + InitializeCertificateTimeout;
        var attempts = 0;

        while (true)
        {
            attempts++;
            if (await _certificateService.GetCertificateAsync(domain) != null)
            {
                _logger.LogInformation(
                    "InitializeCertificate: {domain} has a certificate after {attempts} attempt(s)",
                    domain, attempts);
                return;
            }

            // Suppressed while the issuer was pulsed in the last few seconds or the domain is
            // in failure backoff; the next round asks again.
            await _certificateService.RequestIssuanceAsync(domain);

            if (DateTimeOffset.UtcNow >= deadline)
            {
                _logger.LogWarning(
                    "InitializeCertificate: {domain} still has no certificate after {timeout}s and {attempts} " +
                    "attempt(s). The background issuer will keep trying; the identity is not reachable over " +
                    "HTTPS until it succeeds.",
                    domain, (int)InitializeCertificateTimeout.TotalSeconds, attempts);
                return;
            }

            await Task.Delay(InitializeCertificateRetryDelay);
        }
    }

    //

    private Task DeletePayloads(IdentityRegistration identity)
    {
        var id = identity.Id.ToString();

        // Sanity
        if (string.IsNullOrEmpty(id))
        {
            throw new OdinSystemException("I just stopped you in wiping the wrong stuff (missing id)");
        }

        return Task.Run(async () =>
        {
            if (_config.S3Payload.Enabled)
            {
                _logger.LogInformation("Deleting S3 payload data for {identity.PrimaryDomainName}",
                    identity.PrimaryDomainName);
                var s3 = _serviceProvider.Resolve<IS3PayloadStorage>();
                await s3.DeleteDirectoryAsync(id + "/");
            }
            else
            {
                // Sanity
                if (string.IsNullOrEmpty(PayloadRoot))
                {
                    throw new OdinSystemException("I just stopped you in wiping the wrong stuff (missing PayloadRoot)");
                }

                var identityPayloadDir = Path.Combine(PayloadRoot, id);
                if (Directory.Exists(identityPayloadDir))
                {
                    _logger.LogInformation("Deleting payload dir {dir} on {identity.PrimaryDomainName}",
                        identityPayloadDir, identity.PrimaryDomainName);

                    try
                    {
                        Directory.Delete(identityPayloadDir, true);
                    }
                    catch (Exception e)
                    {
                        _logger.LogError(e, "Error deleting payload in '{path}': {error}", identityPayloadDir, e.Message);
                    }
                }
            }
        });
    }

    //

    private async Task CacheCertificateAsync(IdentityRegistration registration)
    {
        var certificate = await _certificateService.GetCertificateAsync(registration.PrimaryDomainName);
        if (certificate != null)
        {
            _logger.LogInformation("Certificate loaded for {domain}", registration.PrimaryDomainName);
        }
        else
        {
            _logger.LogWarning("No certificate loaded for {domain} (yet)", registration.PrimaryDomainName);
        }
    }

    //

    private async Task InitializeOdinContextCache(IdentityRegistration registration)
    {
        if (_config.Cache.Level2CacheType == Level2CacheType.Redis)
        {
            var scope = _serviceProvider.GetTenantScope(registration.PrimaryDomainName);
            var multiplexer = scope.Resolve<IConnectionMultiplexer>();
            var odinContextCache = scope.Resolve<OdinContextCache>();
            await odinContextCache.InitializePubSub(multiplexer);
        }
    }

    //

    private async Task AnnounceCommittedChangeAfterFailureAsync(IdentityRegistration reg)
    {
        try
        {
            long version;
            await using (var scope = _serviceProvider.BeginLifetimeScope("AnnounceAfterFailure"))
            {
                version = await ReadRegistryVersionAsync(scope.Resolve<SystemDatabase>());
            }

            await AnnounceAsync(version, reg.PrimaryDomainName);
            await EnsureBackgroundServicesMatchStatusAsync(reg.Id);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not propagate the committed status of {domain} after a failed save: {error}",
                reg.PrimaryDomainName, e.Message);
        }
    }

    // Caller holds _registryLock. Returns true if the database holds the status the failed save tried to write.
    private async Task<bool> RefreshStatusFromDatabaseAsync(IdentityRegistration reg, TenantStatusState fallback, Exception saveError)
    {
        var attempted = reg.StatusState;
        try
        {
            RegistrationsRecord record;
            await using (var scope = _serviceProvider.BeginLifetimeScope("RefreshStatus"))
            {
                record = await scope.Resolve<SystemDatabase>().Registrations.GetAsync(reg.Id);
            }

            if (record != null)
            {
                RegistrationJsonMapper.Apply(reg, record.disabled, record.json);
                _logger.LogWarning(saveError, "Saving the status of {domain} failed; status is now {status} as read back from the database",
                    reg.PrimaryDomainName, reg.Status);
                return reg.StatusChangedAt == attempted.StatusChangedAt && reg.Status == attempted.Status;
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not read back the status of {domain} after a failed save: {error}", reg.PrimaryDomainName, e.Message);
        }

        // The local version did not move and the database is unreachable: the commit most likely did not happen
        reg.Status = fallback.Status;
        reg.DisabledReason = fallback.DisabledReason;
        reg.StatusChangedAt = fallback.StatusChangedAt;
        return false;
    }

    public TenantStatus? GetStatus(Guid identityId)
    {
        return _cache.GetValueOrDefault(identityId)?.Status;
    }

    public IdentityRegistration Get(Guid identityId)
    {
        return _cache.GetValueOrDefault(identityId);
    }

    /// <summary>
    /// Whether this node is running the identity's background services. For diagnostics and tests.
    /// </summary>
    public bool AreBackgroundServicesRunning(Guid identityId)
    {
        return _cache.TryGetValue(identityId, out var registration) &&
               _serviceProvider.LookupTenantScope(registration.PrimaryDomainName)?.Resolve<IBackgroundServiceManager>().IsRunning == true;
    }

    /// <summary>
    /// Starts or stops the identity's background services so they match its current status: running
    /// when active or out of quota, stopped when paused or disabled. Idempotent, and serialized per
    /// identity; it reads the status after taking the gate, so concurrent transitions converge on the
    /// last one. Stopping uses <see cref="IBackgroundServiceManager.StopAllAsync"/> rather than
    /// <see cref="IBackgroundServiceManager.ShutdownAsync"/>, which cannot be undone.
    /// </summary>
    private async Task EnsureBackgroundServicesMatchStatusAsync(Guid identityId)
    {
        if (!_config.BackgroundServices.TenantBackgroundServicesEnabled)
        {
            return;
        }

        using (await _backgroundServiceGate.LockAsync(identityId.ToString()))
        {
            var registration = _cache.GetValueOrDefault(identityId);
            if (registration == null)
            {
                // Unloaded meanwhile
                return;
            }

            var scope = _serviceProvider.LookupTenantScope(registration.PrimaryDomainName);
            if (scope == null)
            {
                return;
            }

            var backgroundServiceManager = scope.Resolve<IBackgroundServiceManager>();
            var shouldRun = TenantStatusRules.RunsBackgroundServices(registration.Status);
            var isRunning = backgroundServiceManager.IsRunning;
            if (shouldRun && isRunning)
            {
                return;
            }

            if (shouldRun)
            {
                try
                {
                    await scope.StartTenantBackgroundServices();
                }
                catch
                {
                    // Leave nothing half-started, so the next attempt can start them all again
                    await backgroundServiceManager.StopAllAsync();
                    throw;
                }

                _logger.LogInformation("Started background services for {domain} ({status})",
                    registration.PrimaryDomainName, registration.Status);
            }
            else
            {
                // Also when nothing was started (a paused identity loaded this way): it tells the manager
                // its services are stopped on purpose, so work notifications return instead of waiting
                await backgroundServiceManager.StopAllAsync();

                // Open sockets were accepted before the status changed and can still issue commands
                // (e.g. process the inbox); the middleware refuses their reconnects
                await CloseClientSocketsAsync(scope, registration);

                if (isRunning)
                {
                    _logger.LogInformation("Stopped background services for {domain} ({status})",
                        registration.PrimaryDomainName, registration.Status);
                }
            }
        }
    }

    //

    private async Task CloseClientSocketsAsync(ILifetimeScope scope, IdentityRegistration registration)
    {
        var message = $"identity is {registration.Status}";
        var counts = await Task.WhenAll(
            scope.Resolve<SharedDeviceSocketCollection<AppNotificationHandler>>()
                .RemoveAllSocketsAsync(WebSocketCloseStatus.EndpointUnavailable, message),
            scope.Resolve<SharedDeviceSocketCollection<PeerAppNotificationHandler>>()
                .RemoveAllSocketsAsync(WebSocketCloseStatus.EndpointUnavailable, message));
        var closed = counts.Sum();
        if (closed > 0)
        {
            _logger.LogInformation("Closed {count} client sockets of {domain} ({status})", closed, registration.PrimaryDomainName, registration.Status);
        }
    }

    //

    private async Task StopBackgroundServices(IdentityRegistration registration)
    {
        var scope = _serviceProvider.GetTenantScope(registration.PrimaryDomainName);
        var backgroundServiceManager = scope.Resolve<IBackgroundServiceManager>();
        await backgroundServiceManager.ShutdownAsync();
    }

    //

    private ILifetimeScope GetOrCreateMultiTenantScope(IdentityRegistration registration)
    {
        var scope = _serviceProvider.GetOrAddTenantScope(
            registration.PrimaryDomainName,
            cb => _tenantContainerBuilder(cb, registration, _config));

        return scope;
    }

    //

    private void RemoveMultiTenantScope(string domain)
    {
        _serviceProvider.RemoveTenantScope(domain);
    }

    //

}