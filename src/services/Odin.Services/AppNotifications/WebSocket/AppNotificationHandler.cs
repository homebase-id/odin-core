using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage.Cache;
using Odin.Core.Time;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.AppNotifications.SystemNotifications;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.LiveRelay;
using Odin.Services.Mediator;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;
using Odin.Services.Peer;
using Odin.Services.Peer.Incoming.Drive.Transfer;

#nullable enable

namespace Odin.Services.AppNotifications.WebSocket
{
    /// <summary>
    /// Scoped MediatR handler and per-connection WebSocket command processor.
    ///
    /// The shared subscription and the fan-out of notifications to all connected sockets live
    /// in the per-tenant singleton <see cref="AppNotificationDispatcher"/>; this class delegates
    /// to it. Keeping this class scoped lets it use request/DB-bound services (e.g.
    /// <see cref="PeerInboxProcessor"/>) for the per-connection command loop without making them
    /// captive dependencies of a singleton.
    /// </summary>
    public class AppNotificationHandler :
        INotificationHandler<IClientNotification>,
        INotificationHandler<IDriveNotification>,
        INotificationHandler<InboxItemReceivedNotification>,
        INotificationHandler<ConnectionFinalizedNotification>,
        INotificationHandler<CircleDefinitionChangedNotification>,
        INotificationHandler<DriveDefinitionAddedNotification>,
        INotificationHandler<AppGrantsMayHaveChangedNotification>
    {
        private readonly ILogger<AppNotificationHandler> _logger;
        private readonly AppNotificationDispatcher _dispatcher;
        private readonly PeerInboxProcessor _peerInboxProcessor;
        private readonly LiveRelayRetainedStore _liveRelayRetainedStore;
        private readonly CircleNetworkService _circleNetworkService;
        private readonly OdinConfiguration _configuration;
        private readonly IAppRegistrationService _appRegistrationService;
        private readonly IDriveManager _driveManager;
        private readonly CircleDefinitionService _circleDefinitionService;

        public AppNotificationHandler(
            ILogger<AppNotificationHandler> logger,
            AppNotificationDispatcher dispatcher,
            PeerInboxProcessor peerInboxProcessor,
            LiveRelayRetainedStore liveRelayRetainedStore,
            CircleNetworkService circleNetworkService,
            OdinConfiguration configuration,
            IAppRegistrationService appRegistrationService,
            IDriveManager driveManager,
            CircleDefinitionService circleDefinitionService)
        {
            _logger = logger;
            _dispatcher = dispatcher;
            _peerInboxProcessor = peerInboxProcessor;
            _liveRelayRetainedStore = liveRelayRetainedStore;
            _circleNetworkService = circleNetworkService;
            _configuration = configuration;
            _appRegistrationService = appRegistrationService;
            _driveManager = driveManager;
            _circleDefinitionService = circleDefinitionService;
        }

        //

        /// <summary>
        /// Awaits the configuration when establishing a new web socket connection.  On an app's socket, the app's token
        /// lets the socket follow a change of its grants (<see cref="SocketApp.Token"/>).
        /// </summary>
        public async Task EstablishConnection(
            System.Net.WebSockets.WebSocket webSocket,
            IOdinContext odinContext,
            CancellationToken cancellationToken = default,
            ClientAuthenticationToken? appToken = null)
        {
            var webSocketKey = Guid.NewGuid();
            var deviceSocket = new DeviceSocket
            {
                Key = webSocketKey,
                Socket = webSocket,
                Opener = new SocketApp(null, null, [], null, appToken)
            };
            try
            {
                _dispatcher.AddSocket(deviceSocket);

                await _dispatcher.SubscribeAsync(cancellationToken);
                await AwaitCommands(deviceSocket, odinContext, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // ignore, this exception is expected when the socket is closing behind the scenes
            }
            catch (WebSocketException e) when (e.Message ==
                                               "The remote party closed the WebSocket connection without completing the close handshake.")
            {
                // ignore, this exception is expected when the client doesn't play by the rules
            }
            catch (Exception e) when (deviceSocket.Closing)
            {
                // ignore: the server is closing this socket (its app is no longer authorized), so the pending receive
                // ends however the aborted socket ends it
                _logger.LogDebug(e, "WebSocket {key}: receive ended while the server closed it", webSocketKey);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "WebSocket: {error}", e.Message);
            }
            finally
            {
                await _dispatcher.UnsubscribeAsync(CancellationToken.None);
                await _dispatcher.RemoveSocket(webSocketKey);
                _logger.LogTrace("WebSocket closed");
            }
        }

        //

        private async Task AwaitCommands(
            DeviceSocket deviceSocket,
            IOdinContext odinContext,
            CancellationToken cancellationToken = default)
        {
            var webSocket = deviceSocket.Socket;
            while (!cancellationToken.IsCancellationRequested && webSocket?.State == WebSocketState.Open)
            {
                var buffer = new ArraySegment<byte>(new byte[4096]);
                WebSocketReceiveResult receiveResult;
                using var ms = new MemoryStream();
                do
                {
                    receiveResult = await webSocket.ReceiveAsync(buffer, cancellationToken);
                    ms.Write(buffer.Array!, buffer.Offset, receiveResult.Count);
                } while (!receiveResult.EndOfMessage);

                ms.Seek(0, SeekOrigin.Begin);

                // Its app is no longer authorized and the socket is being closed (AppNotificationDispatcher): nothing more runs
                if (deviceSocket.Closing)
                {
                    continue;
                }

                if (receiveResult.MessageType == WebSocketMessageType.Text) //must be JSON
                {
                    var completeMessage = ms.ToArray();
                    var sharedSecret = odinContext.PermissionsContext.SharedSecretKey;

                    byte[] decryptedBytes;
                    try
                    {
                        decryptedBytes = SharedSecretEncryptedPayload.Decrypt(completeMessage, sharedSecret);
                    }
                    catch (Exception)
                    {
                        // We can get here if the browser forgets to pre-auth the websocket connection...
                        await SendErrorMessageAsync(deviceSocket, "Error decrypting message", cancellationToken);

                        return; // hangup!
                    }

                    SocketCommand? command;
                    var errorText = "Error deserializing socket command";
                    try
                    {
                        command = OdinSystemSerializer.Deserialize<SocketCommand>(decryptedBytes) ?? null;
                    }
                    catch (JsonException e)
                    {
                        command = null;
                        errorText += ": " + e.Message;
                    }

                    if (command == null)
                    {
                        await SendErrorMessageAsync(deviceSocket, errorText, cancellationToken);
                    }
                    else
                    {
                        try
                        {
                            await ProcessCommand(deviceSocket, command, odinContext, cancellationToken);
                        }
                        catch (OperationCanceledException) // also CloseWebSocketException
                        {
                            return;
                        }
                        catch (Exception e)
                        {
                            _logger.LogError(e, "Unhandled exception while processing command: {command}", command.Command);
                            var error = $"Unhandled exception on the backend while processing command: {command.Command}";
                            await SendErrorMessageAsync(deviceSocket, error, cancellationToken);

                            return; // hangup!
                        }
                    }
                }
            }
        }

        //
        // IClientNotification
        //

        // Src: MediatR
        // Dst: PubSub queue (via the per-tenant dispatcher)
        public Task Handle(IClientNotification notification, CancellationToken cancellationToken = default)
        {
            return _dispatcher.PublishClientNotificationAsync(notification);
        }

        //
        // IDriveNotification
        //

        // Src: MediatR
        // Dst: PubSub queue (via the per-tenant dispatcher)
        public Task Handle(IDriveNotification notification, CancellationToken cancellationToken = default)
        {
            if (notification.IgnoreWebSocketNotification)
            {
                return Task.CompletedTask;
            }

            return _dispatcher.PublishDriveNotificationAsync(notification);
        }

        //
        // InboxItemReceivedNotification
        //

        // Src: MediatR
        // Dst: PubSub queue (via the per-tenant dispatcher)
        public Task Handle(InboxItemReceivedNotification notification, CancellationToken cancellationToken = default)
        {
            return _dispatcher.PublishInboxItemReceivedAsync(notification);
        }

        //
        // Where an app's grants (AppGrants) may change
        //

        // Src: MediatR
        // Dst: PubSub queue (via the per-tenant dispatcher), so every node follows the change on its sockets
        public Task Handle(AppGrantsMayHaveChangedNotification notification, CancellationToken cancellationToken = default)
        {
            return _dispatcher.PublishAppGrantsMayHaveChangedAsync(notification.AppId);
        }

        // A new drive may be in every app's grants; any other change is its owner's, but for its anonymous reads and zero
        // knowledge, which DriveManager announces for every app where they change
        public async Task Handle(DriveDefinitionAddedNotification notification, CancellationToken cancellationToken = default)
        {
            var drive = notification.Drive;
            if (!notification.IsNewDrive && OwnerConsoleApp.IsOwnerConsole(drive.AppId))
            {
                return;
            }

            // The drive is stored: a failure here is logged, not thrown back at the write
            try
            {
                await _dispatcher.PublishAppGrantsMayHaveChangedAsync(notification.IsNewDrive ? null : drive.AppId);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Apps could not be told drive {driveId} changed: {error}", drive.Id, e.Message);
            }
        }

        // The connection is stored: a failure here is logged, so the handlers after this one still reset the caches and
        // delete the introduction
        public async Task Handle(ConnectionFinalizedNotification notification, CancellationToken cancellationToken = default)
        {
            try
            {
                await Handle((IClientNotification)notification, cancellationToken);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Apps could not be told of the connection to {odinId}: {error}", notification.OdinId, e.Message);
            }
        }

        // An app's grants list the circles it owns, never what a circle grants: a change is its owner's, its state (enabled)
        // is no one's, and a deleted circle's owner is gone with it
        public async Task Handle(CircleDefinitionChangedNotification notification, CancellationToken cancellationToken = default)
        {
            await Handle((IClientNotification)notification, cancellationToken);

            // After the commit the caller published from: a failure here is logged, not thrown back at it
            try
            {
                switch (notification.Change)
                {
                    case CircleDefinitionChangeType.Deleted:
                        await _dispatcher.PublishAppGrantsMayHaveChangedAsync(null);
                        break;
                    case CircleDefinitionChangeType.Created or CircleDefinitionChangeType.Updated:
                        if ((await _circleDefinitionService.GetCircleAsync(notification.CircleId))?.AppId is { } owner &&
                            !OwnerConsoleApp.IsOwnerConsole(owner))
                        {
                            await _dispatcher.PublishAppGrantsMayHaveChangedAsync(owner);
                        }

                        break;
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Apps could not be told circle {circleId} changed: {error}", notification.CircleId, e.Message);
            }
        }

        //

        /// <param name="appIds">The app a command's error is for, named to a socket that names apps</param>
        private Task SendErrorMessageAsync(DeviceSocket deviceSocket, string errorText, CancellationToken cancellationToken = default,
            IReadOnlyList<Guid>? appIds = null)
        {
            return _dispatcher.SendErrorMessageAsync(deviceSocket, errorText, cancellationToken, appIds);
        }

        //

        private Task SendMessageAsync(
            DeviceSocket deviceSocket,
            string message,
            bool encrypt,
            CancellationToken cancellationToken = default)
        {
            return _dispatcher.SendMessageAsync(deviceSocket, message, encrypt, cancellationToken);
        }

        //

        private async Task ProcessCommand(
            DeviceSocket deviceSocket,
            SocketCommand command,
            IOdinContext odinContext,
            CancellationToken cancellationToken = default)
        {
            //process the command
            switch (command.Command)
            {
                case SocketCommandType.EstablishConnectionRequest:
                    await HandshakeAsync(deviceSocket, command, odinContext, cancellationToken);

                    // Hydrate the freshly-connected socket with the last live-relay data point from
                    // every sender for this app, so a (re)connecting/foregrounding client immediately
                    // sees current state without asking for anything.
                    await FlushRetainedLiveRelayAsync(deviceSocket, deviceSocket.AppId, cancellationToken);
                    break;

                case SocketCommandType.AddAppTokens:
                    await AddAppTokensAsync(deviceSocket, odinContext, command.Data, cancellationToken);
                    break;

                // The data is read inside RunAsAppAsync, so an added app's malformed command fails alone too
                case SocketCommandType.ProcessTransitInstructions:
                    if (await CommandContextAsync(deviceSocket, command, odinContext, cancellationToken) is { } transitContext)
                    {
                        await RunAsAppAsync(deviceSocket, command, async () =>
                        {
                            if (OdinSystemSerializer.Deserialize<ExternalFileIdentifier>(command.Data) is { } d)
                            {
                                await _peerInboxProcessor.ProcessInboxAsync(d.TargetDrive, transitContext);
                            }
                        }, cancellationToken);
                    }
                    break;

                case SocketCommandType.ProcessInbox:
                    if (await CommandContextAsync(deviceSocket, command, odinContext, cancellationToken) is { } inboxContext)
                    {
                        await RunAsAppAsync(deviceSocket, command, async () =>
                        {
                            if (OdinSystemSerializer.Deserialize<ProcessInboxRequest>(command.Data) is { } request)
                            {
                                await _peerInboxProcessor.ProcessInboxAsync(request.TargetDrive, inboxContext, request.BatchSize);
                            }
                        }, cancellationToken);
                    }
                    break;

                case SocketCommandType.ProcessEnrollments:
                    // The app's own way of saying "I am here now" -- the counterpart to the targeted
                    // PendingEnrollmentsAwaiting notification, and the same shape as ProcessInbox above.
                    // Safe to send on every connect: an app sees only the entries for circles it owns, so
                    // an app with none simply finds nothing to do.
                    if (await CommandContextAsync(deviceSocket, command, odinContext, cancellationToken) is not { } enrollingContext)
                    {
                        break;
                    }

                    await RunAsAppAsync(deviceSocket, command, async () =>
                    {
                        var (connections, enrollments) =
                            await _circleNetworkService.ProcessPendingEnrollmentsForAppAsync(enrollingContext);

                        if (enrollments > 0)
                        {
                            _logger.LogInformation(
                                "Socket ProcessEnrollments completed {enrollments} enrollment(s) across {connections} connection(s)",
                                enrollments, connections);
                        }
                    }, cancellationToken);

                    break;

                case SocketCommandType.Ping:
                    var pong = OdinSystemSerializer.Serialize(new { NotificationType = ClientNotificationType.Pong });
                    await SendMessageAsync(deviceSocket, pong, encrypt: true, cancellationToken);
                    break;

                default:
                    await SendErrorMessageAsync(deviceSocket, "Invalid command", cancellationToken);
                    break;
            }
        }

        /// <summary>
        /// The socket's context, its app and drives, and the answer, with the app's grants.  The grants are read before
        /// <see cref="DeviceSocket.AppsLock"/>, which a change of grants waits on; the answer is queued under it, so a change of
        /// these grants is sent after it.
        /// </summary>
        private async Task HandshakeAsync(DeviceSocket deviceSocket, SocketCommand command, IOdinContext odinContext,
            CancellationToken cancellationToken)
        {
            Guid? followAgain = null;
            try
            {
                var options = EstablishConnectionOptions.Parse(command.Data);

                // The app this socket is authenticated as, so app-scoped notifications (e.g. live relay) reach only its sockets
                var appId = odinContext.Caller.OdinClientContext?.AppId?.Value;

                // An app with a token follows its grants: its context is resolved again after the stamp is read, as the
                // upgrade's may predate a change this node has already followed
                var stamp = _dispatcher.GrantsChangeStamp;
                var fromCache = appId is not { } current || _dispatcher.CachedContextIsCurrent(current);
                IOdinContext context;
                AppGrants? grants = null;
                using (fromCache ? null : ReadPastCache.Begin())
                {
                    context = odinContext.Clone();
                    var resolved = true;
                    if (appId != null && deviceSocket.Opener.Token is { } token)
                    {
                        try
                        {
                            context = await AppContextAsync(token, odinContext, fromCache) ?? throw new OdinSecurityException("Invalid token");
                        }
                        catch (Exception e) when (e is not (OdinSecurityException or OdinClientException or OperationCanceledException))
                        {
                            // The upgrade's context, without grants: the app's next change follows them
                            _logger.LogWarning(e, "App {appId}'s socket context could not be resolved again: {error}", appId, e.Message);
                            resolved = false;
                        }
                    }

                    if (resolved && appId is { } id)
                    {
                        grants = await TryReadGrantsAsync(id, context);
                    }
                }

                using (await deviceSocket.AppsLock.LockAsync(cancellationToken))
                {
                    // The context before ApplyTo sets the drives: from then on events reach the socket, and the
                    // dispatcher closes a subscribed socket that has no context as stale
                    deviceSocket.Opener = deviceSocket.Opener with
                    {
                        AppId = appId,
                        Context = context,
                        GrantsVersion = grants?.GrantsVersion
                    };
                    options.ApplyTo(deviceSocket, context.PermissionsContext,
                        odinContext.Caller.OdinClientContext?.AccessRegistrationId?.Value);

                    var response = new EstablishConnectionResponse
                    {
                        StunUrls = _configuration.Stun.ClientUrls(odinContext.Tenant.DomainName),
                        AddsAppTokens = appId != null,
                        Grants = grants?.AnswerTo(options.KnownGrantsVersion)
                    };
                    await SendMessageAsync(
                        deviceSocket,
                        OdinSystemSerializer.Serialize(response),
                        encrypt: true,
                        cancellationToken);

                    // A change heard meanwhile, or grants that couldn't be read: followed once the app is installed
                    if (deviceSocket.Opener.Token != null && (_dispatcher.GrantsChangeStamp != stamp || grants == null))
                    {
                        followAgain = appId;
                    }
                }
            }
            catch (OdinSecurityException e)
            {
                var json = ClientNotificationJson.Of(ClientNotificationType.AuthenticationError, e.Message);
                await SendMessageAsync(
                    deviceSocket,
                    json,
                    encrypt: false,
                    cancellationToken);

                throw new CloseWebSocketException();
            }
            catch (OdinClientException e)
            {
                await SendErrorMessageAsync(deviceSocket, $"[Command:{command.Command}] {e.Message}", cancellationToken);
                throw new CloseWebSocketException();
            }

            if (followAgain is { } changedMeanwhile)
            {
                _dispatcher.FollowAppGrants(changedMeanwhile);
            }
        }

        //

        /// <summary>
        /// The context <paramref name="command"/> runs as: the app it names on a socket that added apps, else the socket's
        /// own.  An app the socket doesn't carry is the client's error, answered and not run.
        /// </summary>
        private async Task<IOdinContext?> CommandContextAsync(DeviceSocket deviceSocket, SocketCommand command,
            IOdinContext odinContext, CancellationToken cancellationToken)
        {
            if (IsOpenersCommand(deviceSocket, command))
            {
                // One with a token follows its grants (AppNotificationDispatcher); one without (owner, V1) keeps the
                // request's context, whose writes are its own
                return deviceSocket.Opener is { Token: not null, Context: { } current } ? current : odinContext;
            }

            var appId = command.AppId!.Value;

            if (deviceSocket.AppOf(appId)?.Context is { } context)
            {
                return context;
            }

            await SendErrorMessageAsync(deviceSocket, $"[Command:{command.Command}] app {appId} is not on this socket", cancellationToken,
                [appId]);
            return null;
        }

        /// <summary>
        /// Runs a command.  As the socket's own app, a failure hangs up as it always has; as an
        /// added app, it is answered with an error and the socket goes on, so one app's failing command doesn't close the
        /// socket for every other app on it.
        /// </summary>
        private async Task RunAsAppAsync(DeviceSocket deviceSocket, SocketCommand command, Func<Task> run,
            CancellationToken cancellationToken)
        {
            if (IsOpenersCommand(deviceSocket, command))
            {
                await run();
                return;
            }

            try
            {
                await run();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogWarning(e, "Socket command {command} for app {appId} failed: {error}", command.Command, command.AppId, e.Message);
                await SendErrorMessageAsync(deviceSocket, $"[Command:{command.Command}] failed for app {command.AppId}", cancellationToken,
                    command.AppId is { } appId ? [appId] : null);
            }
        }

        /// <summary>
        /// An app's context for a socket: from the cache when it is as new as the last change this node heard of
        /// (<see cref="AppNotificationDispatcher.CachedContextIsCurrent"/>), else from the stored grants
        /// </summary>
        private Task<IOdinContext?> AppContextAsync(ClientAuthenticationToken token, IOdinContext odinContext, bool fromCache) =>
            fromCache
                ? AppSocketContext.ResolveAsync(_appRegistrationService, token, odinContext, odinContext.AuthContext, odinContext.ApiVersion)
                : AppSocketContext.RebuildAsync(_appRegistrationService, token, odinContext, odinContext.AuthContext, odinContext.ApiVersion);

        /// <summary>The app's grants; null when they couldn't be read now, logged (the client can still ask /auth/context)</summary>
        private async Task<AppGrants?> TryReadGrantsAsync(Guid appId, IOdinContext appContext)
        {
            try
            {
                return await AppGrants.OfAsync(appId, appContext, _driveManager, await _circleDefinitionService.GetCirclesAsync());
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogWarning(e, "App {appId}'s grants could not be read for its socket: {error}", appId, e.Message);
                return null;
            }
        }

        private static bool IsOpenersCommand(DeviceSocket deviceSocket, SocketCommand command) =>
            command.AppId is not { } appId || appId == deviceSocket.AppId;

        /// <summary>
        /// Adds the apps <paramref name="data"/> names (<see cref="AddAppTokensRequest"/>) to an app's socket, each with its
        /// own token's permissions under the socket's shared secret, and answers with a result per app: one refused
        /// leaves the others and the socket as they are.  An app added again replaces its entry (a renewed token, new
        /// drives).
        /// </summary>
        private async Task AddAppTokensAsync(DeviceSocket deviceSocket, IOdinContext odinContext, string data,
            CancellationToken cancellationToken)
        {
            if (deviceSocket.AppId == null || deviceSocket.DeviceOdinContext?.PermissionsContext?.SharedSecretKey is not { } sharedSecret)
            {
                await SendErrorMessageAsync(deviceSocket,
                    $"[Command:{SocketCommandType.AddAppTokens}] only an app's socket adds apps, after its handshake", cancellationToken);
                return;
            }

            AddAppTokensRequest request;
            try
            {
                request = AddAppTokensRequest.Parse(data);
            }
            catch (OdinClientException e)
            {
                await SendErrorMessageAsync(deviceSocket, $"[Command:{SocketCommandType.AddAppTokens}] {e.Message}", cancellationToken);
                return;
            }

            // No more tokens in one command than a socket adds apps: the bound is per command, not per socket
            if (request.Apps?.Count > DeviceSocket.MaxApps - 1)
            {
                await SendErrorMessageAsync(deviceSocket,
                    $"[Command:{SocketCommandType.AddAppTokens}] at most {DeviceSocket.MaxApps - 1} apps", cancellationToken);
                return;
            }

            // Resolved, with their grants, before the lock, which a change of grants waits on, and after the stamp is read,
            // so a change this node hears meanwhile is followed again (HandshakeAsync)
            var stamp = _dispatcher.GrantsChangeStamp;
            var resolved = new List<ResolvedApp>();
            var tokens = new HashSet<Guid>(); // tokens this command has answered for: one result each
            foreach (var options in request.Apps ?? [])
            {
                var tokenId = ClientAuthenticationToken.TryParse(options?.Token ?? "", out var sent) ? sent.Id : (Guid?)null;
                if (tokenId is { } once && !tokens.Add(once))
                {
                    resolved.Add(new ResolvedApp(null, null, new AddedAppResult(null, "the token is named twice"), null, null, Answered: true));
                    continue;
                }

                var (app, refused) = await TryResolveAppAsync(options, odinContext, sharedSecret);
                AppGrants? grants = null;
                if (app is { AppId: { } appId, Context: { } context })
                {
                    using (_dispatcher.CachedContextIsCurrent(appId) ? null : ReadPastCache.Begin())
                    {
                        grants = await TryReadGrantsAsync(appId, context);
                    }

                    // As a token that couldn't be checked (TryResolveAppAsync): this app alone, and any entry it has stays
                    if (grants == null)
                    {
                        (app, refused) = (null, new AddedAppResult(appId, CouldNotCheck));
                    }
                }

                resolved.Add(new ResolvedApp(tokenId, app is null ? null : app with { GrantsVersion = grants?.GrantsVersion }, refused, grants,
                    options?.KnownGrantsVersion));
            }

            var added = new List<Guid>();
            // Queued under the lock, so a change of these grants is sent after the answer that gives them
            using (await deviceSocket.AppsLock.LockAsync(cancellationToken))
            {
                var apps = deviceSocket.AddedApps.ToList();
                var results = new List<AddedAppResult>();
                var named = new HashSet<Guid>(); // apps this command has answered for: one result each
                foreach (var (tokenId, app, refused, grants, knownGrantsVersion, answered) in resolved)
                {
                    if (answered)
                    {
                        results.Add(refused!);
                        continue;
                    }

                    var answeredFor = app?.AppId ?? refused?.AppId;
                    if (answeredFor is { } appOnce && !named.Add(appOnce))
                    {
                        results.Add(new AddedAppResult(appOnce, "the app is named twice"));
                        continue;
                    }

                    if (app?.AppId is not { } appId)
                    {
                        // An app asked to be replaced and refused is no longer on the socket, what it was added with no longer
                        // holding: found by its app, or by its token when the token itself was refused.  A token that couldn't
                        // be checked now (a server error) isn't a refusal, and leaves its app as it is.
                        if (refused?.Error != CouldNotCheck)
                        {
                            apps = apps.Where(a => (refused?.AppId == null || a.AppId != refused.AppId) &&
                                                   (tokenId == null || a.Context?.Caller?.OdinClientContext?.AccessRegistrationId?.Value != tokenId))
                                .ToList();
                        }

                        results.Add(refused!);
                        continue;
                    }

                    // An app added again replaces its entry; the socket counts its own app, the others and this one
                    var others = apps.Where(a => a.AppId != appId).ToList();
                    if (appId == deviceSocket.AppId)
                    {
                        results.Add(new AddedAppResult(appId, "the socket's own app"));
                    }
                    else if (others.Count + 2 > DeviceSocket.MaxApps)
                    {
                        results.Add(new AddedAppResult(appId, $"a socket carries at most {DeviceSocket.MaxApps} apps"));
                    }
                    else
                    {
                        apps = [.. others, app];
                        added.Add(appId);
                        results.Add(new AddedAppResult(appId, null, grants!.AnswerTo(knownGrantsVersion)));
                    }
                }

                deviceSocket.AddedApps = apps;

                var response = new AppTokensAddedResponse { Apps = results };
                await SendMessageAsync(deviceSocket, OdinSystemSerializer.Serialize(response), encrypt: true, cancellationToken);
            }

            var changedMeanwhile = _dispatcher.GrantsChangeStamp != stamp;
            foreach (var appId in added)
            {
                if (changedMeanwhile)
                {
                    _dispatcher.FollowAppGrants(appId);
                }

                await FlushRetainedLiveRelayAsync(deviceSocket, appId, cancellationToken);
            }
        }

        /// <param name="Answered">The token was named twice, <paramref name="Refused"/> its answer, and nothing resolved</param>
        private sealed record ResolvedApp(Guid? TokenId, SocketApp? App, AddedAppResult? Refused, AppGrants? Grants,
            string? KnownGrantsVersion, bool Answered = false);

        /// <summary>
        /// The app <paramref name="options"/> names, as its bearer route takes its token, with its drives (each one it may
        /// read); or, when refused, why (with the app when known).  Its context carries the socket's
        /// <paramref name="sharedSecret"/>, which every message on the socket is encrypted with.
        /// </summary>
        private async Task<(SocketApp? App, AddedAppResult? Refused)> TryResolveAppAsync(AddedAppOptions? options,
            IOdinContext odinContext, SensitiveByteArray sharedSecret)
        {
            IOdinContext? context = null;
            ClientAuthenticationToken? token = null;
            try
            {
                if (ClientAuthenticationToken.TryParse(options?.Token ?? "", out var parsed))
                {
                    token = parsed;
                    context = await AppContextAsync(token, odinContext, fromCache: true);

                    // Its app known only now: built from the stored grants when a change of them was heard lately
                    if (context?.Caller?.OdinClientContext?.AppId?.Value is { } resolvedAppId &&
                        !_dispatcher.CachedContextIsCurrent(resolvedAppId))
                    {
                        using (ReadPastCache.Begin())
                        {
                            context = await AppContextAsync(token, odinContext, fromCache: false);
                        }
                    }
                }
            }
            catch (Exception e) when (e is OdinSecurityException or OdinClientException)
            {
                _logger.LogDebug("AddAppTokens: an app token was refused: {error}", e.Message);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Not a refusal: the token couldn't be checked now, and this app alone is answered so; the others, the
                // socket and any entry it already has stay as they are
                _logger.LogWarning(e, "AddAppTokens: an app token could not be checked: {error}", e.Message);
                return (null, new AddedAppResult(null, CouldNotCheck));
            }

            if (options == null || context?.Caller?.OdinClientContext?.AppId?.Value is not { } appId ||
                context.PermissionsContext?.SharedSecretKey is not { } appsSharedSecret)
            {
                return (null, new AddedAppResult(null, "the token was refused"));
            }

            // Answered as a refused token: without the proof, the sender learns nothing of the token, not even its app
            if (!ProvesSharedSecret(options.SharedSecretProof, appsSharedSecret, odinContext))
            {
                return (null, new AddedAppResult(null, "the token was refused"));
            }

            context.PermissionsContext.SetSharedSecretKey(sharedSecret.Clone());

            List<Guid> drives;
            try
            {
                drives = EstablishConnectionOptions.ReadableDrives(options.Drives, context.PermissionsContext);
            }
            catch (Exception e) when (e is OdinSecurityException or OdinClientException)
            {
                return (null, new AddedAppResult(appId, e.Message));
            }

            var ownTokenId = context.Caller.OdinClientContext.AccessRegistrationId?.Value;
            if (options.ExcludeOwnWrites && ownTokenId == null)
            {
                // As the handshake refuses it (EstablishConnectionOptions.ApplyTo)
                return (null, new AddedAppResult(appId, "excludeOwnWrites is not available for this app"));
            }

            return (new SocketApp(appId, context, drives, options.ExcludeOwnWrites ? ownTokenId : null, token), null);
        }

        private const string CouldNotCheck = "the token could not be checked now; try again";

        /// <summary>
        /// Whether <paramref name="proof"/> is the socket's own token id encrypted with <paramref name="appsSharedSecret"/>
        /// (<see cref="AddedAppOptions.SharedSecretProof"/>): so the client holds that secret, not the token alone.  Bound to
        /// the socket's token, not to one socket: the same proof adds the app on any socket that token opens, which only
        /// its holder, with its own secret, can send commands on.
        /// </summary>
        private static bool ProvesSharedSecret(SharedSecretEncryptedPayload? proof, SensitiveByteArray appsSharedSecret,
            IOdinContext odinContext)
        {
            if (proof == null || odinContext.Caller?.OdinClientContext?.AccessRegistrationId?.Value is not { } socketsTokenId)
            {
                return false;
            }

            try
            {
                return proof.Decrypt(appsSharedSecret).ToStringFromUtf8Bytes() == socketsTokenId.ToString("D");
            }
            catch (Exception)
            {
                return false;
            }
        }

        private async Task FlushRetainedLiveRelayAsync(DeviceSocket deviceSocket, Guid? appId, CancellationToken cancellationToken)
        {
            if (!appId.HasValue)
            {
                return;
            }

            try
            {
                var entries = await _liveRelayRetainedStore.GetAllForAppAsync(appId.Value, cancellationToken);
                foreach (var entry in entries)
                {
                    var notification = new LiveRelayNotification
                    {
                        SenderOdinId = new OdinId(entry.SenderDomain),
                        ChannelKey = entry.ChannelKey,
                        Blob = entry.Blob,
                        ReceivedAt = new UnixTimeUtc(entry.ReceivedAtMs),
                        TargetAppId = appId.Value
                    };

                    await _dispatcher.SendClientNotificationToSocketAsync(deviceSocket, notification, cancellationToken, [appId.Value]);
                }
            }
            catch (Exception e)
            {
                // Hydration is best-effort; never let it break the socket handshake.
                _logger.LogInformation(e, "Live relay flush-on-connect failed: {error}", e.Message);
            }
        }
    }
}
