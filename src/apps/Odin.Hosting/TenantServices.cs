using System;
using Autofac;
using MediatR;
using Odin.Core.Identity;
using Odin.Core.Storage.Cache;
using Odin.Core.Storage.Factory;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.Contacts;
using Odin.Services.Peer.Keys;
using Odin.Services.Profile;
using Odin.Services.AppNotifications.Data;
using Odin.Services.AppNotifications.Push;
using Odin.Services.AppNotifications.SystemNotifications;
using Odin.Services.AppNotifications.WebSocket;
using Odin.Services.Authentication.Owner;
using Odin.Services.Authentication.Transit;
using Odin.Services.Authentication.YouAuth;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.DataSubscription;
using Odin.Services.DataSubscription.Follower;
using Odin.Services.Drives;
using Odin.Services.Drives.Shares;
using Odin.Services.Drives.FileSystem.Comment;
using Odin.Services.Drives.FileSystem.Comment.Attachments;
using Odin.Services.Drives.FileSystem.Standard;
using Odin.Services.Drives.FileSystem.Standard.Attachments;
using Odin.Services.Drives.Management;
using Odin.Services.Drives.Reactions;
using Odin.Services.Drives.Statistics;
using Odin.Services.Email;
using Odin.Services.EncryptionKeyService;
using Odin.Services.Calling;
using Odin.Services.LiveRelay;
using Odin.Services.Mediator;
using Odin.Services.Membership.CircleMembership;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;
using Odin.Services.Membership.Connections.Requests;
using Odin.Services.Membership.YouAuth;
using Odin.Services.Optimization.Cdn;
using Odin.Services.Peer.Incoming.Drive.Reactions;
using Odin.Services.Peer.Incoming.Drive.Transfer;
using Odin.Services.Peer.Incoming.Drive.Transfer.InboxStorage;
using Odin.Services.Peer.Outgoing.Drive.Query;
using Odin.Services.Peer.Outgoing.Drive.Reactions;
using Odin.Services.Peer.Outgoing.Drive.Transfer;
using Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox;
using Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox.Files;
using Odin.Services.Peer.Outgoing.Network;
using Odin.Hosting.Controllers.Base.Drive;
using Odin.Hosting.Controllers.Home.Service;
using Odin.Services.Background;
using Odin.Services.Drives.FileSystem.Comment.Update;
using Odin.Services.Drives.FileSystem.Standard.Update;
using Odin.Services.Configuration.VersionUpgrade;
using Odin.Services.Configuration.VersionUpgrade.Version0tov1;
using Odin.Services.Configuration.VersionUpgrade.Version1tov2;
using Odin.Services.Configuration.VersionUpgrade.Version2tov3;
using Odin.Services.Configuration.VersionUpgrade.Version3tov4;
using Odin.Services.Configuration.VersionUpgrade.Version4tov5;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.Reactions.Redux.Group;
using Odin.Services.Fingering;
using Odin.Services.LinkMetaExtractor;
using Odin.Services.PublicPage;
using Odin.Services.PublicPage.FreePage;
using Odin.Services.Peer.AppNotification;
using Odin.Services.Membership.Connections.Verification;
using Odin.Services.Peer.Incoming.Drive.Reactions.Group;
using Odin.Services.Registry;
using Odin.Services.Registry.PayloadMove;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Drives.FileSystem.Base.Ttl;
using Odin.Services.PublicPage.Posts;
using Odin.Services.PublicPage.Profile;
using Odin.Services.PublicPage.Sites;
using Odin.Core.Storage.Database.Identity;
using Odin.Services.Authorization;
using Odin.Core.Storage.PubSub;
using Odin.Services.Authorization.Capi;
using Odin.Services.Configuration.VersionUpgrade.Version5tov6;
using Odin.Services.Configuration.VersionUpgrade.Version6tov7;
using Odin.Services.Configuration.VersionUpgrade.Version7tov8;
using Odin.Services.Configuration.VersionUpgrade.Version8tov9;
using Odin.Services.Configuration.VersionUpgrade.Version9tov10;
using Odin.Services.Configuration.VersionUpgrade.Version10tov11;
using Odin.Services.Configuration.VersionUpgrade.Version11tov12;
using Odin.Services.Configuration.VersionUpgrade.Version12tov13;
using Odin.Services.Configuration.VersionUpgrade.Version13tov14;
using Odin.Services.Configuration.VersionUpgrade.Version14tov15;
using Odin.Services.Configuration.VersionUpgrade.Version15tov16;
using Odin.Services.Configuration.VersionUpgrade.Version16tov17;
using Odin.Services.Configuration.VersionUpgrade.Version17tov18;
using Odin.Services.Configuration.VersionUpgrade.Version18tov19;
using Odin.Services.Configuration.VersionUpgrade.Version19tov20;
using Odin.Services.Configuration.VersionUpgrade.Version20tov21;
using Odin.Services.Configuration.VersionUpgrade.Version21tov22;
using Odin.Services.Configuration.VersionUpgrade.Version22tov23;
using Odin.Services.Configuration.VersionUpgrade.Version23tov24;
using Odin.Services.Configuration.VersionUpgrade.Version25tov26;
using Odin.Services.Security.Email;
using Odin.Services.Security.Health;
using Odin.Services.Security.PasswordRecovery.RecoveryPhrase;
using Odin.Services.Security.PasswordRecovery.Shamir;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Services.Tenant.Container;
using Microsoft.Extensions.Logging;
using Odin.Core.Storage.ObjectStorage;
using Odin.Services.Apps.Platform;

namespace Odin.Hosting;

/// <summary>
/// Set up per-tenant services
/// </summary>
public static class TenantServices
{
    internal static ContainerBuilder ConfigureTenantServices(
        ContainerBuilder cb,
        IdentityRegistration registration,
        OdinConfiguration odinConfig)
    {
        //
        // DO NOT CREATE ANY SINGLETONS HERE!
        //
        // Unless you are sure that ALL their dependencies are, and always will be, either:
        // - Singletons
        // - Thread-safe scoped or transient
        //
        // Absolutely do not create singletons that depend on OdinContext or any database related classes.
        //

        cb.RegisterInstance(new OdinIdentity(registration.Id, registration.PrimaryDomainName)).SingleInstance();
        cb.RegisterType<TenantRootScope>().As<ITenantRootScope>().SingleInstance();

        cb.RegisterGeneric(typeof(SharedDeviceSocketCollection<>)).SingleInstance();

        // Per-tenant singletons that own the single WebSocket pub/sub subscription + fan-out.
        // Must be singletons so the RefCountedSubscription is shared across all connections of a
        // tenant (one broker subscription, ref-counted by connection count). Their only
        // dependencies are singleton-safe; per-connection/DB-bound work stays in the scoped
        // AppNotificationHandler / PeerAppNotificationHandler below.
        cb.RegisterType<AppNotificationDispatcher>().AsSelf().SingleInstance();
        cb.RegisterType<PeerAppNotificationDispatcher>().AsSelf().SingleInstance();

        // Per-tenant singleton: holds the per-app async locks that serialize the snapshot
        // read-modify-write; state itself lives in the (Redis-backed) layer-2 cache.
        cb.RegisterType<LiveRelayRetainedStore>().AsSelf().SingleInstance();
        cb.RegisterType<LiveRelayService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<PeerLiveRelayReceiverService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<TurnCredentialRateLimiter>().AsSelf().SingleInstance();
        cb.RegisterType<IceServerService>().AsSelf().InstancePerLifetimeScope();

        cb.RegisterType<ClientRegistrationStorage>().InstancePerLifetimeScope();

        cb.RegisterType<DriveQuery>().InstancePerLifetimeScope();

        cb.RegisterType<NotificationListService>().AsSelf().InstancePerLifetimeScope();

        cb.RegisterType<PushNotificationService>()
            .As<INotificationHandler<ConnectionRequestReceivedNotification>>()
            .As<INotificationHandler<ConnectionRequestAcceptedNotification>>()
            .As<INotificationHandler<ShamirPasswordRecoverySufficientShardsCollectedNotification>>()
            .As<INotificationHandler<ShamirPasswordRecoveryShardCollectedNotification>>()
            .AsSelf()
            .InstancePerLifetimeScope();

        cb.RegisterType<Odin.Services.AppNotifications.Push.Scheduled.ScheduledNotificationService>()
            .AsSelf()
            .InstancePerLifetimeScope();

        cb.RegisterType<LinkMetaExtractor>().As<ILinkMetaExtractor>();

        cb.RegisterType<PushNotificationOutboxAdapter>()
            .As<INotificationHandler<PushNotificationEnqueuedNotification>>()
            .AsSelf()
            .InstancePerLifetimeScope();

        cb.RegisterType<FeedNotificationMapper>()
            .As<INotificationHandler<ReactionContentAddedNotification>>()
            .As<INotificationHandler<NewFeedItemReceived>>()
            .As<INotificationHandler<NewFollowerNotification>>()
            .As<INotificationHandler<DriveFileAddedNotification>>()
            .AsSelf()
            .InstancePerLifetimeScope();

        cb.RegisterType<AppNotificationHandler>()
            .As<INotificationHandler<FileAddedNotification>>()
            .As<INotificationHandler<ConnectionRequestReceivedNotification>>()
            .As<INotificationHandler<ConnectionRequestAcceptedNotification>>()
            .As<INotificationHandler<DriveFileAddedNotification>>()
            .As<INotificationHandler<DriveFileChangedNotification>>()
            .As<INotificationHandler<DriveFileDeletedNotification>>()
            .As<INotificationHandler<InboxItemReceivedNotification>>()
            .As<INotificationHandler<NewFollowerNotification>>()
            .As<INotificationHandler<ReactionContentAddedNotification>>()
            .As<INotificationHandler<ReactionContentDeletedNotification>>()
            .As<INotificationHandler<ReactionPreviewUpdatedNotification>>()
            .As<INotificationHandler<AppNotificationAddedNotification>>()
            .As<INotificationHandler<ConnectionFinalizedNotification>>()
            .As<INotificationHandler<ConnectionChangedNotification>>()
            .As<INotificationHandler<CircleDefinitionChangedNotification>>()
            .As<INotificationHandler<AppGrantsMayHaveChangedNotification>>()
            .As<INotificationHandler<DriveDefinitionAddedNotification>>()
            .As<INotificationHandler<PublicProfileContentPublishedNotification>>()
            .As<INotificationHandler<LiveRelayNotification>>()
            .As<INotificationHandler<PeerSendResultNotification>>()
            .AsSelf()
            .InstancePerLifetimeScope();

        cb.RegisterType<PeerAppNotificationHandler>()
            // .As<INotificationHandler<FileAddedNotification>>()
            .As<INotificationHandler<DriveFileAddedNotification>>()
            .As<INotificationHandler<DriveFileChangedNotification>>()
            .As<INotificationHandler<DriveFileDeletedNotification>>()
            .As<INotificationHandler<ReactionContentAddedNotification>>()
            .As<INotificationHandler<ReactionContentDeletedNotification>>()
            .As<INotificationHandler<ReactionPreviewUpdatedNotification>>()
            // .As<INotificationHandler<AppNotificationAddedNotification>>()
            .AsSelf()
            .InstancePerLifetimeScope();

        cb.RegisterType<IdentityReadyStateService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<Provisioner>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<UninstalledApps>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<TenantConfigService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<TenantContext>().AsSelf().SingleInstance();
        cb.RegisterType<TenantQuotaGuard>().AsSelf().InstancePerLifetimeScope();

        cb.RegisterType<OdinContext>().As<IOdinContext>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<OdinContextCache>().SingleInstance();
        // PreserveExistingDefaults lets the V2 in-process test framework register its own
        // IOdinHttpClientFactory at root scope (routes peer calls back to TestServer) without
        // being shadowed by this tenant-scope registration. Production has no root registration,
        // so this becomes the default as usual.
        cb.RegisterType<OdinHttpClientFactory>()
            .As<IOdinHttpClientFactory>()
            .SingleInstance()
            .PreserveExistingDefaults();
        cb.RegisterType<CapiCallbackSession>().As<ICapiCallbackSession>().SingleInstance();

        cb.RegisterType<HomeCachingService>()
            .AsSelf()
            .As<INotificationHandler<DriveFileAddedNotification>>()
            .As<INotificationHandler<DriveFileChangedNotification>>()
            .As<INotificationHandler<DriveFileDeletedNotification>>()
            .As<INotificationHandler<DriveDefinitionAddedNotification>>()
            .InstancePerLifetimeScope();

        cb.RegisterType<HomeAuthenticatorService>()
            .AsSelf()
            .As<INotificationHandler<ConnectionBlockedNotification>>()
            .As<INotificationHandler<ConnectionFinalizedNotification>>()
            .As<INotificationHandler<ConnectionDeletedNotification>>()
            .InstancePerLifetimeScope();
        
        cb.RegisterType<YouAuthUnifiedService>().As<IYouAuthUnifiedService>().InstancePerLifetimeScope();

        cb.RegisterType<YouAuthDomainRegistrationService>().InstancePerLifetimeScope();
        cb.RegisterType<YouAuthClientMetadataFetcher>().As<IYouAuthClientMetadataFetcher>().InstancePerLifetimeScope();
        cb.RegisterType<YouAuthClientMetadataService>().InstancePerLifetimeScope();

        cb.RegisterType<RecoveryNotifier>().InstancePerLifetimeScope();
        cb.RegisterType<ShamirConfigurationService>().InstancePerLifetimeScope();
        cb.RegisterType<ShamirDealGate>().SingleInstance();
        cb.RegisterType<ShamirReadinessCheckerService>().InstancePerLifetimeScope();
        
        cb.RegisterType<ShamirRecoveryService>().InstancePerLifetimeScope();
        cb.RegisterType<PasswordKeyRecoveryService>().InstancePerLifetimeScope();
        cb.RegisterType<OwnerSecretService>().InstancePerLifetimeScope();
        cb.RegisterType<ZeroKnowledgeKeyService>().InstancePerLifetimeScope();
        cb.RegisterType<ZkDriveConversionService>().InstancePerLifetimeScope();
        cb.RegisterType<ZeroKnowledgeRecoveryService>().InstancePerLifetimeScope();

        cb.RegisterType<OwnerAuthenticationService>()
            .AsSelf()
            .As<INotificationHandler<DriveDefinitionAddedNotification>>()
            .InstancePerLifetimeScope();

        cb.RegisterType<OwnerSecurityHealthService>().AsSelf().InstancePerLifetimeScope();

        cb.RegisterType<DriveManager>().AsSelf().As<IDriveManager>().InstancePerLifetimeScope();
        cb.RegisterType<DriveDeletionService>().InstancePerLifetimeScope();
        cb.RegisterType<DrivePurgeRegistry>().InstancePerLifetimeScope();
        cb.RegisterType<AppUninstallService>().InstancePerLifetimeScope();
        cb.RegisterType<AppDriveService>().InstancePerLifetimeScope();

        // Upload: ALWAYS disk (uploads are never on S3).
        cb.Register(c => new UploadFileStore(new DiskFileStore(c.Resolve<FileReaderWriter>())))
            .AsSelf().SingleInstance();

        // Inbox: ALWAYS disk (we're going to nuke the inbox-on-disk shortly).
        cb.Register(c => new InboxFileStore(new DiskFileStore(c.Resolve<FileReaderWriter>())))
            .AsSelf().SingleInstance();

        // Long-term payload: S3 when S3Payload enabled, else disk.
        cb.Register(c => new LongTermPayloadStore(
                odinConfig.S3Payload.Enabled
                    ? new S3FileStore(c.Resolve<IS3PayloadStorage>(), c.Resolve<ILogger<S3FileStore>>(), odinConfig)
                    : new DiskFileStore(c.Resolve<FileReaderWriter>())))
            .AsSelf().SingleInstance();

        cb.RegisterType<LongTermStorageManager>().InstancePerLifetimeScope();
        cb.RegisterType<PayloadMoveArrivals>().InstancePerLifetimeScope();
        cb.RegisterType<UploadStorageManager>().InstancePerLifetimeScope();
        cb.RegisterType<InboxStorageManager>().InstancePerLifetimeScope();
        // cb.RegisterType<OrphanTestUtil>().InstancePerLifetimeScope();

        cb.RegisterType<DriveAclAuthorizationService>().As<IDriveAclAuthorizationService>().InstancePerLifetimeScope();

        cb.RegisterType<FileSystemResolver>().InstancePerLifetimeScope();
        cb.RegisterType<FileSystemHttpRequestResolver>().InstancePerDependency();

        cb.RegisterType<StandardFileStreamWriter>().InstancePerDependency();
        cb.RegisterType<StandardFilePayloadStreamWriter>().InstancePerDependency();
        cb.RegisterType<FileExpiryScheduler>().InstancePerDependency();
        cb.RegisterType<StandardFileDriveStorageService>().InstancePerLifetimeScope();
        cb.RegisterType<StandardFileDriveQueryService>().InstancePerLifetimeScope();
        cb.RegisterType<StandardFileUpdateWriter>().InstancePerDependency();

        cb.RegisterType<StandardFileSystem>().InstancePerLifetimeScope();

        cb.RegisterType<CommentStreamWriter>().InstancePerDependency();
        cb.RegisterType<CommentPayloadStreamWriter>().InstancePerDependency();
        cb.RegisterType<CommentFileStorageService>().InstancePerLifetimeScope();
        cb.RegisterType<CommentFileQueryService>().InstancePerLifetimeScope();
        cb.RegisterType<CommentFileSystem>().InstancePerLifetimeScope();
        cb.RegisterType<CommentFileUpdateWriter>().InstancePerDependency();

        cb.RegisterType<ReactionContentService>().InstancePerLifetimeScope();
        cb.RegisterType<GroupReactionService>().InstancePerLifetimeScope();

        cb.RegisterType<ReactionPreviewCalculator>()
            .As<INotificationHandler<DriveFileAddedNotification>>()
            .As<INotificationHandler<DriveFileChangedNotification>>()
            .As<INotificationHandler<DriveFileDeletedNotification>>()
            .As<INotificationHandler<ReactionContentAddedNotification>>()
            .As<INotificationHandler<ReactionContentDeletedNotification>>()
            .As<INotificationHandler<AllReactionsByFileDeleted>>();

        cb.RegisterType<FeedWriter>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<AppRegistrationService>()
            .AsSelf()
            .As<IAppRegistrationService>()
            .InstancePerLifetimeScope();

        cb.RegisterType<CircleMembershipService>().InstancePerLifetimeScope();
        cb.RegisterType<CircleShareKeyService>().InstancePerLifetimeScope();
        cb.RegisterType<DriveShareService>().InstancePerLifetimeScope();
        cb.RegisterType<PeerCircleShareKeyService>().InstancePerLifetimeScope();
        cb.RegisterType<IcrKeyService>().InstancePerLifetimeScope();
        cb.RegisterType<CircleDefinitionService>().InstancePerLifetimeScope();

        cb.RegisterType<CircleNetworkService>()
            .AsSelf()
            .As<INotificationHandler<AppRegistrationChangedNotification>>()
            .InstancePerLifetimeScope();

        cb.RegisterType<CircleNetworkRequestService>().InstancePerLifetimeScope();
        cb.RegisterType<CircleNetworkIntroductionService>().AsSelf()
            .As<INotificationHandler<ConnectionFinalizedNotification>>()
            .As<INotificationHandler<ConnectionBlockedNotification>>()
            .As<INotificationHandler<ConnectionDeletedNotification>>()
            .As<INotificationHandler<ConnectionRequestReceivedNotification>>()
            .InstancePerLifetimeScope();

        cb.RegisterType<CircleNetworkVerificationService>().InstancePerLifetimeScope();

        cb.RegisterType<ContactService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<ContactEnrichmentService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<ContactKeysService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<PeerKeysService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<ProfileAttributeService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<ProfilePublishService>()
            .As<INotificationHandler<DriveFileAddedNotification>>()
            .As<INotificationHandler<DriveFileChangedNotification>>()
            .As<INotificationHandler<DriveFileDeletedNotification>>()
            .AsSelf()
            .InstancePerLifetimeScope();
        // Enrichment is client-driven via POST /api/v2/contacts/sync (phase 1). Automatic
        // lifecycle-driven enrichment is deferred — see docs/contact-enrichment-phase2.md.

        cb.RegisterType<FollowerService>().InstancePerLifetimeScope();
        cb.RegisterType<FollowerSuggestionService>().InstancePerLifetimeScope();
        cb.RegisterType<FollowerPerimeterService>().InstancePerLifetimeScope();

        cb.RegisterType<PeerOutbox>().InstancePerLifetimeScope();

        cb.RegisterType<PeerInboxProcessor>().InstancePerLifetimeScope();
        cb.RegisterType<PeerInboxDriveQueue>().AsSelf().SingleInstance();
        cb.RegisterType<InboxDrainOnQuery>().InstancePerLifetimeScope();
        cb.RegisterType<V2BatchCollectionQueryService>().InstancePerLifetimeScope();

        cb.RegisterType<TransitAuthenticationService>()
            .As<INotificationHandler<ConnectionFinalizedNotification>>()
            .As<INotificationHandler<ConnectionBlockedNotification>>()
            .As<INotificationHandler<ConnectionDeletedNotification>>()
            .AsSelf()
            .InstancePerLifetimeScope();

        cb.RegisterType<IdentitiesIFollowAuthenticationService>().InstancePerLifetimeScope();

        cb.RegisterType<FollowerAuthenticationService>().InstancePerLifetimeScope();

        cb.RegisterType<FeedDriveDistributionRouter>()
            .As<INotificationHandler<DriveFileAddedNotification>>()
            .As<INotificationHandler<DriveFileChangedNotification>>()
            .As<INotificationHandler<DriveFileDeletedNotification>>()
            .As<INotificationHandler<ReactionPreviewUpdatedNotification>>()
            .InstancePerLifetimeScope();

        cb.RegisterType<FeedCircleChannelReadGrants>()
            .AsSelf()
            .As<INotificationHandler<DriveDefinitionAddedNotification>>()
            .InstancePerLifetimeScope();

        cb.RegisterType<TransitInboxBoxStorage>().InstancePerLifetimeScope();
        cb.RegisterType<PeerOutgoingTransferService>().InstancePerLifetimeScope();

        cb.RegisterType<PeerOutboxProcessorMediatorAdapter>()
            .As<INotificationHandler<OutboxItemAddedNotification>>()
            .AsSelf();

        cb.RegisterType<ExchangeGrantService>().InstancePerLifetimeScope();

        cb.RegisterType<PeerDriveQueryService>().InstancePerLifetimeScope();

        cb.RegisterType<PeerReactionSenderService>().AsSelf().InstancePerLifetimeScope();

        cb.RegisterType<PeerIncomingReactionService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<PeerIncomingGroupReactionInboxRouterService>().AsSelf().InstancePerLifetimeScope();

        cb.RegisterType<PublicPrivateKeyService>()
            .AsSelf()
            .InstancePerLifetimeScope();

        cb.RegisterType<StaticFileContentService>().AsSelf().InstancePerLifetimeScope();

        cb.RegisterType<V0ToV1VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V1ToV2VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V2ToV3VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V3ToV4VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V4ToV5VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V5ToV6VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V6ToV7VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V7ToV8VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V8ToV9VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V9ToV10VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V10ToV11VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V11ToV12VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<LegacyDefinitionStore>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<V12ToV13VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V13ToV14VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V14ToV15VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V15ToV16VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V16ToV17VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V17ToV18VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V18ToV19VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V19ToV20VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V20ToV21VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V21ToV22VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V22ToV23VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V23ToV24VersionMigrationService>().InstancePerLifetimeScope();
        cb.RegisterType<V25ToV26VersionMigrationService>().InstancePerLifetimeScope();

        cb.RegisterType<VersionUpgradeRunState>().AsSelf().SingleInstance();
        cb.RegisterType<VersionUpgradeService>().InstancePerLifetimeScope();
        cb.RegisterType<VersionUpgradeScheduler>().InstancePerLifetimeScope();

        cb.RegisterType<PeerAppNotificationService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<CircleNetworkStorage>().InstancePerDependency();

        cb.RegisterType<WebfingerService>().As<IWebfingerService>().InstancePerLifetimeScope();
        cb.RegisterType<DidService>().As<IDidService>().InstancePerLifetimeScope();
        cb.RegisterType<OwnClientMetadataService>().As<IOwnClientMetadataService>().InstancePerLifetimeScope();
        cb.RegisterType<EmailPublicKeyService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<MailActivationService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<EmailHealthVerifier>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<EmailSetupStateService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<EmailKeyMaterialWriter>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<EmailAppService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<HomebasePublicPageService>().As<HomebasePublicPageService>().InstancePerLifetimeScope();
        cb.RegisterType<PublicSiteSwitch>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<FreePageStore>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<LinkPreviewAuthenticationService>().As<LinkPreviewAuthenticationService>().InstancePerLifetimeScope();


        cb.RegisterType<HomebaseProfileContentService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<HomebaseChannelContentService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<HomebaseSsrService>().AsSelf().InstancePerLifetimeScope();
        cb.RegisterType<PageTextService>().AsSelf().InstancePerLifetimeScope();

        cb.RegisterType<Defragmenter>().AsSelf().InstancePerDependency();

        // Tenant background services
        cb.AddTenantBackgroundServices(registration);

        // Tenant database services
        cb.ConfigureDatabaseServices(registration.Id, odinConfig);

        // Tenant cache services
        cb.AddTenantCaches(registration.Id.ToString());

        // Tenant PubSub services
        cb.AddTenantPubSub(registration.Id.ToString(), odinConfig.Redis.Enabled);

        return cb;
    }

    //

    internal static void ConfigureDatabaseServices(
        this ContainerBuilder cb,
        Guid identityId,
        OdinConfiguration config)
    {
        switch (config.Database.Type)
        {
            case DatabaseType.Sqlite:
            {
                var tenantPathManager = new TenantPathManager(config, identityId);
                cb.AddSqliteIdentityDatabaseServices(identityId, tenantPathManager.GetIdentityDatabasePath());
                break;
            }
            case DatabaseType.Postgres:
                cb.AddPgsqlIdentityDatabaseServices(
                    identityId,
                    config.Database.ConnectionString);
                break;
            default:
                throw new InvalidOperationException($"Unsupported database type: {config.Database.Type}");
        }
    }

    //
}