using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Odin.Core.Exceptions;
using Odin.Core.Logging.CorrelationId;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Wrappers;
using Odin.Core.Time;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Configuration.Eula;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.EncryptionKeyService;
using Odin.Services.Membership.CircleMembership;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;
using Odin.Services.Registry;
using Odin.Services.Security;
using Odin.Services.Security.PasswordRecovery.RecoveryPhrase;
using Odin.Services.Security.PasswordRecovery.Shamir;
using Odin.Services.Util;

namespace Odin.Services.Configuration;

/// <summary>
/// Manages initial setup and system configuration for the identity and owner-app
/// </summary>
public class TenantConfigService(
    TenantContext tenantContext,
    IIdentityRegistry registry,
    IDriveManager driveManager,
    PublicPrivateKeyService publicPrivateKeyService,
    IcrKeyService icrKeyService,
    PasswordKeyRecoveryService recoverService,
    CircleMembershipService circleMembershipService,
    ICorrelationContext correlationContext,
    IdentityDatabase identityDatabase,
    ShamirConfigurationService shamirConfigurationService,
    IdentityReadyStateService identityReadyState,
    Provisioner provisioner)
{
    internal const string ConfigContextKey = "b9e1c2a3-e0e0-480e-a696-ce602b052d07";

    private static readonly SingleKeyValueStorage ConfigStorage =
        TenantSystemStorage.CreateSingleKeyValueStorage(Guid.Parse(ConfigContextKey));

    public async Task InitializeAsync()
    {
        var tenantSettings = await GetTenantSettingsAsync();
        tenantContext.UpdateSystemConfig(tenantSettings);
        tenantContext.UpdateDataVersion((await GetVersionInfoAsync()).DataVersionNumber);
    }

    public async Task<TenantVersionInfo> ForceVersionNumberAsync(int version)
    {
        TenantVersionInfo newVersion = new TenantVersionInfo()
        {
            DataVersionNumber = version,
            LastUpgraded = UnixTimeUtc.Now().milliseconds
        };

        await ConfigStorage.UpsertAsync(identityDatabase.KeyValueCached, TenantVersionInfo.Key, newVersion);
        await ConfigStorage.DeleteAsync(identityDatabase.KeyValueCached, FailedUpgradeVersionInfo.Key);
        tenantContext.UpdateDataVersion(newVersion.DataVersionNumber);

        return newVersion;
    }

    /// <summary>
    /// Increments the version number and returns the new version
    /// </summary>
    public async Task<TenantVersionInfo> IncrementVersionAsync()
    {
        var currentVersion = await ConfigStorage.GetAsync<TenantVersionInfo>(identityDatabase.KeyValueCached, TenantVersionInfo.Key) ??
                             new TenantVersionInfo()
                             {
                                 DataVersionNumber = 0,
                                 LastUpgraded = 0
                             };

        var newVersion = new TenantVersionInfo()
        {
            DataVersionNumber = ++currentVersion.DataVersionNumber,
            LastUpgraded = UnixTimeUtc.Now().milliseconds
        };

        await ConfigStorage.UpsertAsync(identityDatabase.KeyValueCached, TenantVersionInfo.Key, newVersion);
        tenantContext.UpdateDataVersion(newVersion.DataVersionNumber);

        return newVersion;
    }

    /// <summary>
    /// Increments the version number and returns the new version
    /// </summary>
    public async Task SetVersionFailureInfoAsync(int dataVersionNumber)
    {
        var info = new FailedUpgradeVersionInfo
        {
            FailedDataVersionNumber = dataVersionNumber,
            BuildVersion = Version.VersionText,
            LastAttempted = UnixTimeUtc.Now().milliseconds,
            CorrelationId = correlationContext?.Id
        };

        await ConfigStorage.UpsertAsync(identityDatabase.KeyValueCached, FailedUpgradeVersionInfo.Key, info);
    }

    public async Task<FailedUpgradeVersionInfo> GetVersionFailureInfoAsync()
    {
        return await ConfigStorage.GetAsync<FailedUpgradeVersionInfo>(identityDatabase.KeyValueCached, FailedUpgradeVersionInfo.Key);
    }

    public async Task<TenantVersionInfo> GetVersionInfoAsync()
    {
        var info = await ConfigStorage.GetAsync<TenantVersionInfo>(identityDatabase.KeyValueCached, TenantVersionInfo.Key);
        return info ?? new TenantVersionInfo
        {
            DataVersionNumber = 0,
            LastUpgraded = 0
        };
    }

    public Task<bool> IsIdentityServerConfiguredAsync()
    {
        return identityReadyState.IsIdentityServerConfiguredAsync();
    }

    public Task<UnixTimeUtc?> GetFirstRunDateAsync()
    {
        return identityReadyState.GetFirstRunDateAsync();
    }

    public async Task<bool> IsEulaSignatureRequiredAsync(IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();

        var info = await ConfigStorage.GetAsync<List<EulaSignature>>(identityDatabase.KeyValueCached, EulaSystemInfo.StorageKey);
        if (info == null || !info.Any())
        {
            return true;
        }

        var signature = info.SingleOrDefault(signature => signature.Version == EulaSystemInfo.RequiredVersion);
        return signature == null;
    }

    public EulaVersionResponse GetRequiredEulaVersion(IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();
        return new EulaVersionResponse()
        {
            Version = EulaSystemInfo.RequiredVersion
        };
    }

    public async Task<List<EulaSignature>> GetEulaSignatureHistoryAsync(IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();

        var signatures = await ConfigStorage.GetAsync<List<EulaSignature>>(identityDatabase.KeyValueCached, EulaSystemInfo.StorageKey) ??
                         new List<EulaSignature>();

        return signatures;
    }

    public async Task MarkEulaSignedAsync(MarkEulaSignedRequest request, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();

        OdinValidationUtils.AssertNotNull(request, nameof(request));
        OdinValidationUtils.AssertNotNullOrEmpty(request.Version, nameof(request.Version));

        if (request.Version != EulaSystemInfo.RequiredVersion)
        {
            throw new OdinClientException("Invalid Eula version");
        }

        var signatures = await ConfigStorage.GetAsync<List<EulaSignature>>(identityDatabase.KeyValueCached, EulaSystemInfo.StorageKey) ??
                         new List<EulaSignature>();

        signatures.Add(new EulaSignature()
        {
            SignatureDate = UnixTimeUtc.Now(),
            Version = request.Version,
            SignatureBytes = request.SignatureBytes
        });

        await ConfigStorage.UpsertAsync(identityDatabase.KeyValueCached, EulaSystemInfo.StorageKey, signatures);
    }

    public async Task CreateInitialKeysAsync(IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();
        await recoverService.CreateInitialKeyAsync(odinContext);
        await icrKeyService.CreateInitialKeysAsync(odinContext);
        await publicPrivateKeyService.CreateInitialKeysAsync(odinContext);
    }

    /// <summary>
    /// Configures aspects of the owner's identity that require the master key
    /// </summary>
    public async Task EnsureInitialOwnerSetupAsync(InitialSetupRequest request, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();

        // Before anything is done, so a refused call uses up no first-run token and leaves no half setup: a core app's
        // drive the provisioning below doesn't make (one defined zero knowledge, the owner's browser's to make) and that
        // isn't there.  One it does make is there by the time the list is walked, and left as it is
        foreach (var rd in request.Drives ?? [])
        {
            if (rd.TargetDrive?.Alias?.Value is { } id && Reserved.SystemDriveSharingModel(id)?.IsZeroKnowledgeDrive() == true &&
                await driveManager.GetDriveAsync(id) == null)
            {
                DriveManager.AssertNotAMissingCoreAppDrive(rd);
            }
        }

        if (request.FirstRunToken.HasValue)
        {
            await registry.MarkRegistrationComplete(request.FirstRunToken.GetValueOrDefault());
        }

        await provisioner.EnsureAllAsync(odinContext);

        foreach (var rd in request.Drives ?? new List<CreateDriveRequest>())
        {
            await CreateDriveIfNotExistsAsync(rd, odinContext);
        }

        //Create additional circles last in case they rely on any of the drives above
        foreach (var rc in request.Circles ?? new List<CreateCircleRequest>())
        {
            await CreateCircleIfNotExistsAsync(rc, odinContext);
        }

        await using var tx = await identityDatabase.BeginStackedTransactionAsync();

        var keyValuePairs = new List<(Guid key, object value)>
        {
            (TenantSettings.ConfigKey, TenantSettings.Default),
            (FirstRunInfo.Key, new FirstRunInfo() { FirstRunDate = UnixTimeUtc.Now().milliseconds })
        };

        await ConfigStorage.UpsertManyAsync(identityDatabase.KeyValueCached, keyValuePairs);

        tx.Commit();
    }

    /// <summary>
    /// Creates the drives an identity starts with.  Kept here because the version ladder calls it --
    /// <c>VersionUpgradeService</c> does a single up-front pass so migrations can assume every drive
    /// exists, but those of an app the owner uninstalled.  The set itself comes from <see cref="PlatformApps"/>.
    /// </summary>
    public async Task EnsureSystemDrivesExist(IOdinContext odinContext)
    {
        await provisioner.EnsureDrivesAsync(odinContext);
    }

    public async Task UpdateSystemFlagAsync(UpdateFlagRequest request, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();

        if (!Enum.TryParse(typeof(TenantConfigFlagNames), request.FlagName, true, out var flag))
        {
            throw new OdinClientException("Invalid flag name", OdinClientErrorCode.InvalidFlagName);
        }

        var cfg = await LoadTenantSettingsForChangeAsync();

        switch (flag)
        {
            case TenantConfigFlagNames.AnonymousVisitorsCanViewWhoIFollow:
                cfg.AnonymousVisitorsCanViewWhoIFollow = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.AuthenticatedIdentitiesCanViewWhoIFollow:
                cfg.AuthenticatedIdentitiesCanViewWhoIFollow = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.ConnectedIdentitiesCanViewWhoIFollow:
                // Every connection gets the key from this setting (GetAdditionalPermissionKeysForConnectedIdentities).
                cfg.AllConnectedIdentitiesCanViewWhoIFollow = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.AnonymousVisitorsCanViewConnections:
                cfg.AnonymousVisitorsCanViewConnections = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.AuthenticatedIdentitiesCanViewConnections:
                cfg.AuthenticatedIdentitiesCanViewConnections = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.ConnectedIdentitiesCanViewConnections:
                // Every connection gets the key from this setting (GetAdditionalPermissionKeysForConnectedIdentities).
                cfg.AllConnectedIdentitiesCanViewConnections = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.HideOwnerCirclesFromApps:
                cfg.HideOwnerCirclesFromApps = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.AuthenticatedIdentitiesCanReactOnAnonymousDrives:
                cfg.AuthenticatedIdentitiesCanReactOnAnonymousDrives = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.AuthenticatedIdentitiesCanCommentOnAnonymousDrives:
                cfg.AuthenticatedIdentitiesCanCommentOnAnonymousDrives = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.ConnectedIdentitiesCanReactOnAnonymousDrives:
                cfg.ConnectedIdentitiesCanReactOnAnonymousDrives = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.ConnectedIdentitiesCanCommentOnAnonymousDrives:
                cfg.ConnectedIdentitiesCanCommentOnAnonymousDrives = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.DisableAutoAcceptIntroductionsForTests:
                cfg.DisableAutoAcceptIntroductionsForTests = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.DisableAutoAcceptConnectionRequests:
                cfg.DisableAutoAcceptConnectionRequests = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.SendMonthlySecurityHealthReport:
                cfg.SendMonthlySecurityHealthReport = bool.Parse(request.Value);
                break;

            case TenantConfigFlagNames.DisableAllowIntroductions:
                cfg.DisableAllowIntroductions = bool.Parse(request.Value);
                break;


            default:
                throw new OdinClientException("Flag name is valid but not handled", OdinClientErrorCode.UnknownFlagName);
        }

        await SaveTenantSettingsAsync(cfg);
    }

    /// <summary>
    /// The one flag the Chat app may change, so no master key is asserted; every other goes through
    /// <see cref="UpdateSystemFlagAsync"/>.
    /// </summary>
    public async Task UpdateMonthlySecurityHealthReportAsync(bool enabled, IOdinContext odinContext)
    {
        SecurityStatusCaller.Assert(odinContext);

        var cfg = await LoadTenantSettingsForChangeAsync();
        cfg.SendMonthlySecurityHealthReport = enabled;
        await SaveTenantSettingsAsync(cfg);
    }

    // Never TenantSettings.Default, which every tenant shares
    private async Task<TenantSettings> LoadTenantSettingsForChangeAsync() =>
        await ConfigStorage.GetAsync<TenantSettings>(identityDatabase.KeyValueCached, TenantSettings.ConfigKey) ?? new TenantSettings();

    private async Task SaveTenantSettingsAsync(TenantSettings cfg)
    {
        await ConfigStorage.UpsertAsync(identityDatabase.KeyValueCached, TenantSettings.ConfigKey, cfg);

        //TODO: eww, use mediator instead
        tenantContext.UpdateSystemConfig(cfg);
    }

    public void AssertCanUseAutoPasswordRecovery(IOdinContext odinContext)
    {
        shamirConfigurationService.AssertCanUseAutomatedRecovery();
    }

    public async Task<TenantSettings> GetTenantSettingsAsync()
    {
        return await ConfigStorage.GetAsync<TenantSettings>(identityDatabase.KeyValueCached, TenantSettings.ConfigKey) ??
               TenantSettings.Default;
    }

    public async Task<OwnerAppSettings> GetOwnerAppSettingsAsync(IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();
        return await ConfigStorage.GetAsync<OwnerAppSettings>(identityDatabase.KeyValueCached, OwnerAppSettings.ConfigKey) ??
               OwnerAppSettings.Default;
    }

    public async Task UpdateOwnerAppSettingsAsync(OwnerAppSettings newSettings, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();
        await ConfigStorage.UpsertAsync(identityDatabase.KeyValueCached, OwnerAppSettings.ConfigKey, newSettings);
    }

    public async Task DeleteFailureInfo()
    {
        await ConfigStorage.DeleteAsync(identityDatabase.KeyValueCached, FailedUpgradeVersionInfo.Key);
    }
    //

    /// <summary>
    /// Registers the apps an identity starts with.  Kept here for <c>V0ToV1MigrationService</c>, which
    /// calls it directly.  The set comes from <see cref="PlatformApps"/>.
    /// </summary>
    public async Task EnsurePlatformApps(IOdinContext odinContext)
    {
        await provisioner.EnsureAppsAsync(odinContext);
    }





    private async Task<bool> CreateCircleIfNotExistsAsync(CreateCircleRequest request, IOdinContext odinContext)
    {
        var existingCircleDef = await circleMembershipService.GetCircleAsync(request.Id, odinContext);
        if (null == existingCircleDef)
        {
            await circleMembershipService.CreateCircleDefinitionAsync(request, odinContext);
            return true;
        }

        return false;
    }

    private async Task<bool> CreateDriveIfNotExistsAsync(CreateDriveRequest request, IOdinContext odinContext)
    {
        var drive = await driveManager.GetDriveAsync(request.TargetDrive.Alias);

        if (null == drive)
        {
            DriveManager.AssertNotAMissingCoreAppDrive(request);
            await driveManager.CreateDriveAsync(request, odinContext);
            return true;
        }

        return false;
    }

}