using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Json;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Storage.Cache;
using Odin.Core.Storage.PubSub;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Drives.Management;
using Odin.Services.Mediator;
using Odin.Services.Membership.Circles;
using Odin.Services.Peer;
using Odin.Services.Peer.Incoming.Drive.Transfer;
using Odin.Services.Tenant.Container;

#nullable enable

namespace Odin.Services.AppNotifications.WebSocket
{
    /// <summary>
    /// Per-tenant singleton that owns the single pub/sub subscription and fans WebSocket
    /// notifications out to all connected device sockets.
    ///
    /// Extracted from <see cref="AppNotificationHandler"/> so the <see cref="RefCountedSubscription"/>
    /// is shared across every connection of a tenant: connection #1 registers the one broker
    /// subscription, subsequent connections ref-count onto it, and the last to disconnect tears
    /// it down. Previously each connection (its own request scope) created its own handler and
    /// therefore its own subscription, so a single notification was delivered once PER connected
    /// socket (N copies for N devices).
    ///
    /// Only singleton-safe dependencies are held here. Per-connection / DB-bound work (the command
    /// loop, inbox processing) stays in the scoped <see cref="AppNotificationHandler"/>.
    /// </summary>
    public class AppNotificationDispatcher
    {
        public const string NotificationChannel = nameof(AppNotificationHandler);

        private readonly ILogger<AppNotificationDispatcher> _logger;
        private readonly ITenantRootScope _tenantRootScope;
        private readonly ITenantPubSub _pubSub;
        private readonly SharedDeviceSocketCollection<AppNotificationHandler> _deviceSocketCollection;
        private readonly RefCountedSubscription _notificationSubscription;

        // Per-drive coalescer for server-side inbox drains triggered by InboxItemReceived
        // notifications. The cached gate (TableInboxCached.GetReadyCountAsync) keeps repeat
        // drains cheap, but under arrival bursts we'd still do redundant DB work; this keeps
        // it to one in-flight drain per drive per process. Lazy<Task> ensures GetOrAdd's
        // value factory races never start more than one drain task.
        private readonly ConcurrentDictionary<Guid, Lazy<Task>> _inFlightDrains = new();

        /// <summary>
        /// How long after a change of grants is heard this node's caches may still hold what it replaced: other nodes'
        /// cache invalidations travel over Redis, which takes milliseconds when it works.  A minute leaves room for a slow
        /// or reconnecting subscriber and costs only uncached builds of the sockets that join meanwhile.
        /// </summary>
        public static readonly TimeSpan CacheInvalidationWindow = TimeSpan.FromSeconds(60);

        // How many changes of app grants this node has heard of (see GrantsChangeStamp), and when it heard the last for
        // every app, and for each app
        private long _grantsChanges;
        private long _lastChangeHeardAt;
        private readonly ConcurrentDictionary<Guid, long> _lastAppChangeHeardAt = new();

        // A follow that failed on something other than a refusal is tried again a few times, a few seconds apart
        private const int MaxFollowRetries = 3;
        private static readonly TimeSpan FollowRetryDelay = TimeSpan.FromSeconds(5);
        private static readonly Guid EveryApp = Guid.Empty;
        private readonly ConcurrentDictionary<Guid, int> _followRetries = new();

        // The apps whose grants are yet to be followed, and whether all are; one runner at a time drains them
        private readonly object _followGate = new();
        private readonly HashSet<Guid> _appsToFollow = [];
        private bool _followAllApps;
        private bool _following;

        public AppNotificationDispatcher(
            ILogger<AppNotificationDispatcher> logger,
            ITenantRootScope tenantRootScope,
            ITenantPubSub pubSub,
            SharedDeviceSocketCollection<AppNotificationHandler> deviceSocketCollection)
        {
            _logger = logger;
            _tenantRootScope = tenantRootScope;
            _pubSub = pubSub;
            _deviceSocketCollection = deviceSocketCollection;
            _notificationSubscription = new RefCountedSubscription(_pubSub, NotificationChannel, NotificationHandler);
        }

        //
        // Connection lifecycle (called per-connection by AppNotificationHandler)
        //

        public void AddSocket(DeviceSocket deviceSocket) => _deviceSocketCollection.AddSocket(deviceSocket);

        public Task RemoveSocket(Guid key) => _deviceSocketCollection.RemoveSocket(key);

        public async Task SubscribeAsync(CancellationToken cancellationToken = default)
        {
            // Nothing was heard while this node had no subscription: as if a change of grants were heard now
            if (await _notificationSubscription.SubscribeAsync(cancellationToken))
            {
                HearGrantsChange(null);
            }
        }

        public Task UnsubscribeAsync(CancellationToken cancellationToken = default) =>
            _notificationSubscription.UnsubscribeAsync(cancellationToken);

        //

        private async Task NotificationHandler(JsonEnvelope envelope)
        {
            var message = envelope.DeserializeMessage();

            switch (message)
            {
                case ClientNotificationMessage notification:
                    await WsPublishAsync(notification);
                    return;
                case DriveNotificationMessage notification:
                    await WsPublishAsync(notification);
                    return;
                case InboxItemReceivedNotificationMessage notification:
                    await WsPublishAsync(notification);
                    return;
                case DriveKeysChangedMessage changed:
                    await CloseSocketsGrantedDriveAsync(changed.DriveId);
                    return;
                case AppGrantsMayHaveChangedMessage changed:
                    HearGrantsChange(changed.AppId);
                    FollowAppGrants(changed.AppId);
                    return;
                case null:
                    _logger.LogError("Received null message");
                    return;
                default:
                    _logger.LogError("Unknown message type: {message}", message.GetType().Name);
                    return;
            }
        }

        //
        // IClientNotification
        //

        // Src: MediatR
        // Dst: PubSub queue
        public async Task PublishClientNotificationAsync(IClientNotification notification)
        {
            var shouldEncrypt =
                !(notification.NotificationType is ClientNotificationType.ConnectionRequestAccepted
                    or ClientNotificationType.ConnectionRequestReceived);

            var json = ClientNotificationJson.Of(notification.NotificationType, notification.GetClientData());

            var message = new ClientNotificationMessage
            {
                ShouldEncrypt = shouldEncrypt,
                Json = json,
                // App-targeted notifications are delivered only to sockets of the matching app;
                // null means broadcast to all sockets (existing behaviour).
                TargetAppId = (notification as IAppTargetedClientNotification)?.TargetAppId,
            };

            await _pubSub.PublishAsync(NotificationChannel, JsonEnvelope.Create(message));
        }

        //

        /// <summary>
        /// Serializes and sends a single client notification directly to one socket (bypassing
        /// pub/sub). Used to flush retained state to a socket as it (re)connects.
        /// </summary>
        public Task SendClientNotificationToSocketAsync(
            DeviceSocket deviceSocket,
            IClientNotification notification,
            CancellationToken cancellationToken = default,
            IReadOnlyList<Guid>? appIds = null)
        {
            var json = ClientNotificationJson.Of(notification.NotificationType, notification.GetClientData());

            return SendMessageAsync(deviceSocket, json, encrypt: true, cancellationToken, deviceSocket.NamesApps ? appIds : null);
        }

        //

        // Src: PubSub queue
        // Dst: WebSocket
        private async Task WsPublishAsync(ClientNotificationMessage notification)
        {
            IEnumerable<DeviceSocket> sockets = _deviceSocketCollection.GetAll().Values;
            IReadOnlyList<Guid>? appIds = null;

            // App-targeted notifications only reach sockets carrying that app, or the owner's of no app
            if (notification.TargetAppId == IAppTargetedClientNotification.OwnersOwnClient)
            {
                sockets = sockets.Where(ds => ds.AppId == null && ds.DeviceOdinContext?.Caller?.IsOwner == true);
            }
            else if (notification.TargetAppId is { } targetAppId)
            {
                sockets = sockets.Where(ds => ds.Carries(targetAppId));
                appIds = [targetAppId];
            }

            foreach (var deviceSocket in sockets)
            {
                await SendMessageAsync(
                    deviceSocket,
                    notification.Json,
                    notification.ShouldEncrypt,
                    appIds: deviceSocket.NamesApps ? appIds : null);
            }
        }

        //
        // IDriveNotification
        //

        // Src: MediatR
        // Dst: PubSub queue
        public async Task PublishDriveNotificationAsync(IDriveNotification notification)
        {
            var message = new DriveNotificationMessage
            {
                NotificationType = notification.NotificationType,
                File = notification.File,
                IsDeleteNotification = notification is DriveFileDeletedNotification,
                ServerFileHeader = notification.ServerFileHeader,
                PreviousServerFileHeader = (notification as DriveFileDeletedNotification)?.PreviousServerFileHeader,
                OriginTokenId = notification.OdinContext?.RequestTokenId
            };

            await _pubSub.PublishAsync(NotificationChannel, JsonEnvelope.Create(message));
        }

        //

        // Src: PubSub queue
        // Dst: WebSocket
        private async Task WsPublishAsync(DriveNotificationMessage notification)
        {
            var sockets = _deviceSocketCollection.GetAll().Values
                .Where(ds => ds.Hears(notification.File.DriveId, notification.OriginTokenId))
                .ToList();

            if (sockets.Count == 0)
            {
                return;
            }

            await using var scope = _tenantRootScope.BeginLifetimeScope();
            if (scope == null)
            {
                return;
            }

            await DriveEventMessage.PublishAsync(notification.File.DriveId, notification.NotificationType,
                notification.ServerFileHeader, notification.PreviousServerFileHeader, sockets, scope.Resolve<IDriveManager>(),
                scope.Resolve<IDriveAclAuthorizationService>(),
                (socket, json, appIds) => SendMessageAsync(socket, json, encrypt: true, appIds: appIds), _logger,
                notification.OriginTokenId);
        }

        //
        // InboxItemReceivedNotification
        //

        // TODO: This notification is largely redundant now. TryDrainInboxForDriveAsync runs
        // synchronously before we send InboxItemReceived to clients, and any
        // DriveFileAddedNotification it produces fans out as FileAdded over the same WS
        // (via PublishDriveNotificationAsync) — carrying the actual file header. The bare
        // "something arrived" ping is therefore useful only when no FileAdded will follow.
        // Suppress per TransferFileType once clients have migrated: keep it for types that
        // don't produce a FileAdded (e.g. read receipts, reactions) and drop it for the rest.

        // Src: MediatR
        // Dst: PubSub queue
        public async Task PublishInboxItemReceivedAsync(InboxItemReceivedNotification notification)
        {
            var message = new InboxItemReceivedNotificationMessage
            {
                NotificationType = notification.NotificationType,
                TargetDrive = notification.TargetDrive,
                FileSystemType = notification.FileSystemType,
                TransferFileType = notification.TransferFileType,
            };

            await _pubSub.PublishAsync(NotificationChannel, JsonEnvelope.Create(message));
        }

        // Src: PubSub queue
        // Dst: WebSocket
        private async Task WsPublishAsync(InboxItemReceivedNotificationMessage notification)
        {
            var notificationDriveId = notification.TargetDrive.Alias;

            // Opportunistic server-side inbox drain, mirroring the QueryBatch path.
            // We use an owner-acting context already cached on a locally-subscribed
            // DeviceSocket; any DriveFileAdded events the drain produces will fan out
            // through PublishDriveNotificationAsync onto the same sockets.
            await TryDrainInboxForDriveAsync(notificationDriveId);

            var translated = new TranslatedClientNotification(notification.NotificationType,
                OdinSystemSerializer.Serialize(new
                {
                    TargetDrive = notification.TargetDrive,
                    notification.TransferFileType,
                    notification.FileSystemType
                }));

            await SerializeSendToAllDevicesForDrive(notificationDriveId, translated, false);
        }

        //
        // A drive's keys changed
        //

        // Src: a drive becoming zero knowledge
        // Dst: PubSub queue, so every node closes its own sockets
        public async Task PublishDriveKeysChangedAsync(Guid driveId)
        {
            await _pubSub.PublishAsync(NotificationChannel, JsonEnvelope.Create(new DriveKeysChangedMessage { DriveId = driveId }));
        }

        // Src: PubSub queue
        // Dst: WebSocket
        // A socket keeps the context it authenticated with, whose grant on the drive predates the change: each one granted
        // the drive, or yet to subscribe, is closed, but the owner's, and its client reconnects with a context of now
        private async Task CloseSocketsGrantedDriveAsync(Guid driveId)
        {
            var closed = await _deviceSocketCollection.RemoveSocketsAsync(
                ds => ds.DeviceOdinContext == null || ds.Apps.Any(app => app.Context is { } context &&
                    context.Caller?.HasMasterKey != true && context.PermissionsContext is { } permissions &&
                    (permissions.HasDrivePermission(driveId, DrivePermission.Read) ||
                     permissions.HasDrivePermission(driveId, DrivePermission.Write))),
                WebSocketCloseStatus.NormalClosure, "a drive's keys changed; reconnect");

            if (closed > 0)
            {
                _logger.LogInformation("Closed {count} sockets: the keys of drive {driveId} changed", closed, driveId);
            }
        }

        //
        // An app's grants may have changed
        //

        // Src: AppNotificationHandler
        // Dst: PubSub queue, so every node follows the change on its own sockets
        public async Task PublishAppGrantsMayHaveChangedAsync(Guid? appId)
        {
            await _pubSub.PublishAsync(NotificationChannel, JsonEnvelope.Create(new AppGrantsMayHaveChangedMessage { AppId = appId }));
        }

        /// <summary>
        /// Moves on each time this node hears any app's grants may have changed.  Read before building an app's context and
        /// again once the app is on a socket: if it moved, the change may have been followed while the app wasn't there
        /// yet, so <see cref="FollowAppGrants"/> follows it again.  One count for every app: it may follow more than it
        /// needs, never less.
        /// </summary>
        public long GrantsChangeStamp => Interlocked.Read(ref _grantsChanges);

        /// <summary>
        /// Whether this node's caches are taken to hold every change of <paramref name="appId"/>'s grants it heard of: none
        /// heard, or the last, for it or for every app, longer than <see cref="CacheInvalidationWindow"/> ago.  Otherwise a
        /// context is built from the stored grants (<see cref="ReadPastCache"/>).
        /// </summary>
        public bool CachedContextIsCurrent(Guid appId)
        {
            if (Interlocked.Read(ref _grantsChanges) == 0)
            {
                return true;
            }

            var now = Environment.TickCount64;
            var window = (long)CacheInvalidationWindow.TotalMilliseconds;
            return now - Interlocked.Read(ref _lastChangeHeardAt) > window &&
                   (!_lastAppChangeHeardAt.TryGetValue(appId, out var heard) || now - heard > window);
        }

        /// <summary>
        /// Follows <paramref name="appId"/>'s grants (null: every app's) on this node's sockets, detached: on the in-process
        /// broker a message is handled on the channel's reader, which the drive events wait on.  Changes that come while a
        /// follow runs are gathered and followed once it is done, by the same runner.
        /// </summary>
        public void FollowAppGrants(Guid? appId)
        {
            lock (_followGate)
            {
                if (appId is { } id)
                {
                    _appsToFollow.Add(id);
                }
                else
                {
                    _followAllApps = true;
                }

                if (_following)
                {
                    return;
                }

                _following = true;
            }

            StartDetached(FollowGatheredAppGrantsAsync);
        }

        /// <summary>
        /// Starts <paramref name="work"/> on its own, without the caller's execution context: a sweep's
        /// <see cref="ReadPastCache"/> scope, and the reads it made once, stay with the sweep
        /// </summary>
        private static void StartDetached(Func<Task> work)
        {
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(work);
            }
        }

        // The window opens for the app the change is for, or for every app; the stamp moves for any
        private void HearGrantsChange(Guid? appId)
        {
            if (appId is { } id)
            {
                _lastAppChangeHeardAt[id] = Environment.TickCount64;
            }
            else
            {
                Interlocked.Exchange(ref _lastChangeHeardAt, Environment.TickCount64);
            }

            Interlocked.Increment(ref _grantsChanges);
        }

        /// <summary>
        /// Follows <paramref name="appId"/> (null: every app) again in a few seconds, after a failure that wasn't a refusal,
        /// up to <see cref="MaxFollowRetries"/> times in a row
        /// </summary>
        private void FollowAgainLater(Guid? appId)
        {
            var key = appId ?? EveryApp;
            var tries = _followRetries.AddOrUpdate(key, 1, (_, count) => count + 1);
            if (tries > MaxFollowRetries)
            {
                _followRetries.TryRemove(key, out _);
                _logger.LogWarning("Gave up following app {appId}'s grants after {tries} tries", appId?.ToString() ?? "(every app)",
                    tries);
                return;
            }

            StartDetached(async () =>
            {
                await Task.Delay(FollowRetryDelay);
                FollowAppGrants(appId);
            });
        }

        private async Task FollowGatheredAppGrantsAsync()
        {
            while (true)
            {
                HashSet<Guid>? appIds;
                lock (_followGate)
                {
                    if (!_followAllApps && _appsToFollow.Count == 0)
                    {
                        _following = false;
                        return;
                    }

                    appIds = _followAllApps ? null : [.. _appsToFollow];
                    _followAllApps = false;
                    _appsToFollow.Clear();
                }

                await FollowAppGrantsAsync(appIds);
            }
        }

        // Src: PubSub queue
        // Dst: WebSocket
        // Each of the apps (null: all) on this node's sockets whose context can be built again
        private async Task FollowAppGrantsAsync(IReadOnlySet<Guid>? appIds)
        {
            HashSet<Guid>? handling = null;
            try
            {
                var entries = _deviceSocketCollection.GetAll().Values
                    .Where(socket => !socket.Closing)
                    .SelectMany(socket => socket.Apps
                        .Where(app => app.Token != null && app.AppId is { } id && (appIds == null || appIds.Contains(id)))
                        .Select(app => (Socket: socket, AppId: app.AppId!.Value)))
                    .ToList();

                handling = entries.Select(entry => entry.AppId).ToHashSet();

                // An app no socket here carries any more has nothing left to try again
                foreach (var appId in (appIds ?? (IEnumerable<Guid>)_followRetries.Keys).Where(id => id != EveryApp && !handling.Contains(id)).ToList())
                {
                    _followRetries.TryRemove(appId, out _);
                }

                if (entries.Count == 0)
                {
                    if (appIds == null)
                    {
                        _followRetries.TryRemove(EveryApp, out _);
                    }

                    return;
                }

                await using var scope = _tenantRootScope.BeginLifetimeScope();
                if (scope == null)
                {
                    return;
                }

                // This node's caches may not have dropped what the change replaced yet; a fresh scope, so each sweep reads
                using var pastCache = ReadPastCache.Begin();
                var registrations = scope.Resolve<IAppRegistrationService>();
                var driveManager = scope.Resolve<IDriveManager>();
                var circles = await scope.Resolve<CircleDefinitionService>().GetCirclesAsync();
                var failed = new HashSet<Guid>();
                foreach (var (socket, appId) in entries)
                {
                    try
                    {
                        await FollowAppGrantsAsync(socket, appId, registrations, driveManager, circles);
                    }
                    catch (Exception e)
                    {
                        // This one tried again later, the others still followed now
                        _logger.LogWarning(e, "WebSocket {key}: could not follow app {appId}'s grants: {error}", socket.Key, appId,
                            e.Message);
                        failed.Add(appId);
                    }
                }

                foreach (var appId in handling)
                {
                    if (failed.Contains(appId))
                    {
                        FollowAgainLater(appId);
                    }
                    else
                    {
                        _followRetries.TryRemove(appId, out _);
                    }
                }

                if (appIds == null)
                {
                    _followRetries.TryRemove(EveryApp, out _);
                }
            }
            catch (Exception e)
            {
                // All it was following, tried again later
                _logger.LogWarning(e, "Could not follow a change of app grants: {error}", e.Message);
                if (appIds == null)
                {
                    FollowAgainLater(null);
                }
                else
                {
                    foreach (var appId in handling ?? appIds)
                    {
                        FollowAgainLater(appId);
                    }
                }
            }
        }

        /// <summary>
        /// Follows <paramref name="appId"/>'s grants on <paramref name="socket"/>: its context built again from its token
        /// (which checks the token) and the grants read from that same context.  Grants that differ from those the client
        /// was last given are installed with the context, which keeps only the drives it may still read, and sent
        /// (<see cref="ClientNotificationType.AppGrantsChanged"/>); an app whose token no longer builds is taken off, and the
        /// socket it opened is closed after telling it.  Built outside <see cref="DeviceSocket.AppsLock"/>, which is held
        /// only to compare and swap the app and queue the message.
        /// </summary>
        private async Task FollowAppGrantsAsync(DeviceSocket socket, Guid appId, IAppRegistrationService registrations,
            IDriveManager driveManager, IReadOnlyList<CircleDefinition> circles)
        {
            while (true)
            {
                var app = socket.AppOf(appId);
                if (app?.Token is not { } token ||
                    socket.DeviceOdinContext is not { PermissionsContext.SharedSecretKey: { } sharedSecret } socketsContext)
                {
                    return;
                }

                var context = await RebuildAsync(token, socketsContext, registrations);
                var grants = context == null ? null : await AppGrants.OfAsync(appId, context, driveManager, circles);

                var closeSocket = false;
                using (await socket.AppsLock.LockAsync())
                {
                    if (socket.Closing)
                    {
                        return;
                    }

                    // Replaced meanwhile (added again, or followed by another change): build it again
                    if (!ReferenceEquals(socket.AppOf(appId), app))
                    {
                        continue;
                    }

                    var isOpener = ReferenceEquals(socket.Opener, app);
                    if (grants == null)
                    {
                        closeSocket = isOpener;
                        if (isOpener)
                        {
                            socket.MarkClosing();
                        }
                        else
                        {
                            socket.AddedApps = socket.AddedApps.Where(a => !ReferenceEquals(a, app)).ToList();
                            await SendGrantsAsync(socket, AppGrants.RemovedFor(appId));
                        }
                    }
                    else if (app.GrantsVersion != grants.GrantsVersion)
                    {
                        if (!isOpener)
                        {
                            context!.PermissionsContext.SetSharedSecretKey(sharedSecret.Clone());
                        }

                        var followed = app with { Context = context, Drives = StillReadable(app.Drives, context!), GrantsVersion = grants.GrantsVersion };
                        if (isOpener)
                        {
                            socket.Opener = followed;
                        }
                        else
                        {
                            socket.AddedApps = socket.AddedApps.Select(a => ReferenceEquals(a, app) ? followed : a).ToList();
                        }

                        await SendGrantsAsync(socket, grants);
                    }
                }

                if (closeSocket)
                {
                    // Detached: the runner follows the other sockets rather than wait on this client
                    StartDetached(() => TellAndCloseAsync(socket, appId));
                }

                return;
            }
        }

        private async Task TellAndCloseAsync(DeviceSocket socket, Guid appId)
        {
            try
            {
                await SendGrantsAsync(socket, AppGrants.RemovedFor(appId), closingMessage: true);
                await _deviceSocketCollection.RemoveSocket(socket.Key, WebSocketCloseStatus.PolicyViolation, "the app is no longer authorized");
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "WebSocket {key}: could not close the socket of app {appId}: {error}", socket.Key, appId, e.Message);
            }
        }

        private Task SendGrantsAsync(DeviceSocket socket, AppGrants grants, bool closingMessage = false) =>
            SendMessageAsync(socket, grants.ToNotificationJson(), encrypt: true, appIds: socket.NamesApps ? [grants.AppId] : null,
                closingMessage: closingMessage);

        /// <summary>The app's context from <paramref name="token"/> and the stored grants, as the socket resolved it; null when refused</summary>
        private static async Task<IOdinContext?> RebuildAsync(ClientAuthenticationToken token, IOdinContext socketsContext,
            IAppRegistrationService registrations)
        {
            try
            {
                return await AppSocketContext.RebuildAsync(registrations, token, socketsContext, socketsContext.AuthContext,
                    socketsContext.ApiVersion);
            }
            catch (Exception e) when (e is OdinSecurityException or OdinClientException)
            {
                return null;
            }
        }

        private static List<Guid> StillReadable(IEnumerable<Guid> drives, IOdinContext context) =>
            drives.Where(driveId => context.PermissionsContext.HasDrivePermission(driveId, DrivePermission.Read)).ToList();

        //

        private async Task TryDrainInboxForDriveAsync(Guid driveId)
        {
            var deviceOdinContext = DrainingContext(driveId);

            if (deviceOdinContext == null)
            {
                return;
            }

            var lazy = _inFlightDrains.GetOrAdd(driveId,
                id => new Lazy<Task>(() => RunDrainAsync(id, deviceOdinContext)));

            try
            {
                await lazy.Value;
            }
            catch (Exception e)
            {
                // InboxDrainOnQuery already swallows and logs internally; this is defensive
                // so a drain failure can never break the WS notification fan-out.
                _logger.LogInformation(e, "Inbox drain on WS notify failed: {error}", e.Message);
            }
        }

        /// <summary>
        /// The first context of any app on any socket that may process <paramref name="driveId"/>'s inbox: on a socket
        /// carrying several apps, the drive's own app among them.  Read without building each socket's list of apps.
        /// </summary>
        private IOdinContext? DrainingContext(Guid driveId)
        {
            foreach (var socket in _deviceSocketCollection.GetAll().Values)
            {
                if (socket.Closing)
                {
                    continue;
                }

                if (socket.DeviceOdinContext is { } own && PeerInboxDriveQueue.IsAuthorizedToDrain(driveId, own))
                {
                    return own;
                }

                foreach (var app in socket.AddedApps)
                {
                    if (app.Context is { } added && PeerInboxDriveQueue.IsAuthorizedToDrain(driveId, added))
                    {
                        return added;
                    }
                }
            }

            return null;
        }

        private async Task RunDrainAsync(Guid driveId, IOdinContext deviceOdinContext)
        {
            try
            {
                await using var scope = _tenantRootScope.BeginLifetimeScope();
                if (scope == null)
                {
                    return;
                }

                var drain = scope.Resolve<InboxDrainOnQuery>();
                await drain.DrainIfReadyAsync(driveId, deviceOdinContext);
            }
            finally
            {
                _inFlightDrains.TryRemove(driveId, out _);
            }
        }

        //

        private async Task SerializeSendToAllDevicesForDrive(
            Guid targetDriveId,
            IClientNotification notification,
            bool encrypt,
            CancellationToken cancellationToken = default)
        {
            var json = ClientNotificationJson.Of(notification.NotificationType, notification.GetClientData());

            foreach (var deviceSocket in _deviceSocketCollection.GetAll().Values)
            {
                if (deviceSocket.Hears(targetDriveId, writerTokenId: null) && !cancellationToken.IsCancellationRequested)
                {
                    var appIds = deviceSocket.NamesApps ? AppIdsOf(deviceSocket.AppsHearing(targetDriveId, writerTokenId: null)) : null;
                    await SendMessageAsync(deviceSocket, json, encrypt, cancellationToken, appIds);
                }
            }
        }

        //

        public async Task SendErrorMessageAsync(DeviceSocket deviceSocket, string errorText, CancellationToken cancellationToken = default,
            IReadOnlyList<Guid>? appIds = null)
        {
            var json = ClientNotificationJson.Of(ClientNotificationType.Error, errorText);
            await SendMessageAsync(
                deviceSocket,
                json,
                deviceSocket.HasSharedSecret,
                cancellationToken,
                deviceSocket.NamesApps ? appIds : null);
        }

        //

        /// <param name="appIds">The apps on the socket <paramref name="message"/> is for, which the caller gives only to a socket
        /// that names apps (<see cref="DeviceSocket.NamesApps"/>), deciding that once for the message; null otherwise</param>
        public async Task SendMessageAsync(
            DeviceSocket deviceSocket,
            string message,
            bool encrypt,
            CancellationToken cancellationToken = default,
            IReadOnlyList<Guid>? appIds = null,
            bool closingMessage = false)
        {
            var socket = deviceSocket.Socket;

            // A closing socket gets only the message that tells it why, waited for, as the close follows it
            if (socket is not { State: WebSocketState.Open } || cancellationToken.IsCancellationRequested ||
                deviceSocket.Closing != closingMessage)
            {
                return;
            }

            try
            {
                if (encrypt)
                {
                    if (deviceSocket.DeviceOdinContext == null)
                    {
                        // Removed at once; not awaited, so a client slow to answer the close cannot hold up the others
                        _ = _deviceSocketCollection.RemoveSocket(deviceSocket.Key);
                        _logger.LogInformation("Invalid/Stale Device found; removing from list; closing socket");
                        throw new WebSocketException("Missing device odin context");
                    }

                    if (deviceSocket.DeviceOdinContext.PermissionsContext?.SharedSecretKey == null)
                    {
                        throw new OdinSystemException("Cannot encrypt message without shared secret key");
                    }

                    var key = deviceSocket.DeviceOdinContext.PermissionsContext.SharedSecretKey;
                    var encryptedPayload = SharedSecretEncryptedPayload.Encrypt(message.ToUtf8ByteArray(), key);
                    message = OdinSystemSerializer.Serialize(encryptedPayload);
                }

                var payload = new ClientNotificationPayload()
                {
                    IsEncrypted = encrypt,
                    Payload = message,
                    AppIds = appIds
                };

                var json = OdinSystemSerializer.Serialize(payload);
                if (closingMessage)
                {
                    await deviceSocket.SendMessageAsync(json, cancellationToken);
                }
                else
                {
                    await deviceSocket.FireAndForgetAsync(json, _logger, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                // ignore, this exception is expected when the socket is closing behind the scenes
            }
            catch (WebSocketException e)
            {
                _logger.LogInformation("WebSocketException: {error}", e.Message);
            }
            catch (Exception e)
            {
                //HACK: need to find out what is trying to write when the response is complete
                _logger.LogError(e, "SendMessageAsync: {error}", e.Message);
                deviceSocket.Abort(_logger, "message could not be prepared", e);
            }
        }

        //

        private static List<Guid> AppIdsOf(IEnumerable<SocketApp> apps) =>
            apps.Select(app => app.AppId).OfType<Guid>().ToList();

        private class ClientNotificationMessage
        {
            public required bool ShouldEncrypt { get; init; }
            public required string Json { get; init; }

            // When set, deliver only to sockets authenticated as this app; null = broadcast to all.
            public Guid? TargetAppId { get; init; }
        }

        private class DriveNotificationMessage
        {
            public required ClientNotificationType NotificationType { get; init; }
            public required InternalDriveFileId File { get; init; }
            public required bool IsDeleteNotification { get; init; }
            public required ServerFileHeader ServerFileHeader { get; init; }
            public required ServerFileHeader? PreviousServerFileHeader { get; init; }

            /// <summary>
            /// The token of the request that made the write, for sockets that exclude their own writes; null for
            /// a write not made by a request of its own (job, inbox, system work)
            /// </summary>
            public Guid? OriginTokenId { get; init; }
        }

        private class InboxItemReceivedNotificationMessage
        {
            public required ClientNotificationType NotificationType { get; init; }
            public required TargetDrive TargetDrive { get; init; }
            public required FileSystemType FileSystemType { get; init; }
            public required TransferFileType TransferFileType { get; init; }
        }

        private class DriveKeysChangedMessage
        {
            public required Guid DriveId { get; init; }
        }

        private class AppGrantsMayHaveChangedMessage
        {
            public Guid? AppId { get; init; }
        }
    }
}
