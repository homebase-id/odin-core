using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.Extensions.Logging;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Mediator;
using Odin.Services.Peer.AppNotification;
using Odin.Services.Util;

#nullable enable

namespace Odin.Services.AppNotifications.WebSocket
{
    /// <summary>
    /// Scoped MediatR handler and per-connection WebSocket command processor for the peer-app
    /// notification pipeline. The shared subscription and notification fan-out live in the
    /// per-tenant singleton <see cref="PeerAppNotificationDispatcher"/>; this class delegates to
    /// it. Kept scoped so it can use the request/DB-bound <see cref="PeerAppNotificationService"/>
    /// for connection authentication without making it a captive dependency of a singleton.
    /// </summary>
    public class PeerAppNotificationHandler :
        INotificationHandler<IClientNotification>,
        INotificationHandler<IDriveNotification>
    {
        private const string InvalidToken = "Invalid Token";

        private readonly ILogger<PeerAppNotificationHandler> _logger;
        private readonly PeerAppNotificationDispatcher _dispatcher;
        private readonly PeerAppNotificationService _peerAppNotificationService;

        public PeerAppNotificationHandler(
            ILogger<PeerAppNotificationHandler> logger,
            PeerAppNotificationDispatcher dispatcher,
            PeerAppNotificationService peerAppNotificationService)
        {
            _logger = logger;
            _dispatcher = dispatcher;
            _peerAppNotificationService = peerAppNotificationService;
        }

        //

        /// <summary>
        /// Awaits the configuration when establishing a new web socket connection
        /// </summary>
        /// <param name="apiVersion">The API version of the route the socket came in on: its events answer what a request on
        /// it does (<see cref="Drives.FileSystem.Base.DriveFileUtility.AnswersVersionUpdated"/>)</param>
        public async Task EstablishConnection(
            System.Net.WebSockets.WebSocket webSocket,
            IOdinContext odinContext,
            CancellationToken cancellationToken = default,
            int apiVersion = 1)
        {
            var webSocketKey = Guid.NewGuid();
            var closeStatus = WebSocketCloseStatus.NormalClosure;
            var closeReason = "";
            try
            {
                var deviceSocket = new DeviceSocket
                {
                    Key = webSocketKey,
                    Socket = webSocket,
                };
                _dispatcher.AddSocket(deviceSocket);

                await _dispatcher.SubscribeAsync(cancellationToken);
                await AwaitCommands(deviceSocket, odinContext, apiVersion, cancellationToken);
            }
            catch (CloseWebSocketException e)
            {
                (closeStatus, closeReason) = (e.Status, e.Reason);
            }
            catch (OperationCanceledException)
            {
                // ignore, this exception is expected when the socket is closing behind the scenes
            }
            catch (WebSocketException e) when (e.Message ==
                                               "The remote party closed the WebSocket connection without completing the close handshake.")
            {
                // ignore, this exception is expected when the client doesn't play by the rules; yea!  the rulez
            }
            catch (Exception e)
            {
                _logger.LogError(e, "WebSocket: {error}", e.Message);
            }
            finally
            {
                await _dispatcher.UnsubscribeAsync(CancellationToken.None);
                await _dispatcher.RemoveSocket(webSocketKey, closeStatus, closeReason);
                _logger.LogTrace("WebSocket closed");
            }
        }

        //

        private async Task AwaitCommands(
            DeviceSocket deviceSocket,
            IOdinContext currentOdinContext,
            int apiVersion,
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

                if (receiveResult.MessageType == WebSocketMessageType.Text) //must be JSON
                {
                    var completeMessage = ms.ToArray();
                    byte[] decryptedBytes;

                    try
                    {
                        if (deviceSocket.DeviceOdinContext == null)
                        {
                            var authenticationPackage = OdinSystemSerializer.Deserialize<SocketAuthenticationPackage>(completeMessage);

                            OdinValidationUtils.AssertNotNull(authenticationPackage, "authenticationPackage");
                            OdinValidationUtils.AssertNotNull(authenticationPackage!.ClientAuthToken64,
                                nameof(authenticationPackage.ClientAuthToken64));
                            OdinValidationUtils.AssertNotNull(authenticationPackage.SharedSecretEncryptedOptions,
                                nameof(authenticationPackage.SharedSecretEncryptedOptions));

                            var clientAuthToken64 = authenticationPackage.ClientAuthToken64;
                            var authenticated = await HandleAuthentication(clientAuthToken64, currentOdinContext, apiVersion);
                            deviceSocket.Opener = deviceSocket.Opener with { Context = authenticated };
                            decryptedBytes =
                                authenticationPackage.SharedSecretEncryptedOptions!.Decrypt(authenticated
                                    .PermissionsContext.SharedSecretKey);
                        }
                        else
                        {
                            var sharedSecret = deviceSocket.DeviceOdinContext.PermissionsContext!.SharedSecretKey;
                            decryptedBytes = SharedSecretEncryptedPayload.Decrypt(completeMessage, sharedSecret);
                        }
                    }
                    catch (OdinSecurityException)
                    {
                        // The handshake's token was refused.  The error first, then a PolicyViolation close, so the client
                        // can tell "fetch a new token" from a server going away.
                        await _dispatcher.SendUnencryptedNowAsync(deviceSocket,
                            ClientNotificationJson.Of(ClientNotificationType.AuthenticationError, InvalidToken), cancellationToken);
                        throw new CloseWebSocketException(WebSocketCloseStatus.PolicyViolation, InvalidToken);
                    }
                    catch (Exception)
                    {
                        // We can get here if the browser forgets to pre-auth the websocket connection...
                        const string error = "Error decrypting message";
                        if (deviceSocket.DeviceOdinContext == null)
                        {
                            // Unencrypted and closed right after, so waited for as the refusal above is
                            await _dispatcher.SendUnencryptedNowAsync(deviceSocket,
                                ClientNotificationJson.Of(ClientNotificationType.Error, error), cancellationToken);
                        }
                        else
                        {
                            await SendErrorMessageAsync(deviceSocket, error, cancellationToken);
                        }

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
                            await ProcessCommand(deviceSocket, command, cancellationToken);
                        }
                        catch (OperationCanceledException)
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

        private Task SendErrorMessageAsync(DeviceSocket deviceSocket, string errorText, CancellationToken cancellationToken = default)
        {
            return _dispatcher.SendErrorMessageAsync(deviceSocket, errorText, cancellationToken);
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

        private async Task ProcessCommand(DeviceSocket deviceSocket, SocketCommand command, CancellationToken cancellationToken = default)
        {
            if (null == deviceSocket.DeviceOdinContext)
            {
                throw new OdinSystemException("DeviceOdinContext is null");
            }

            var odinContext = deviceSocket.DeviceOdinContext;

            //process the command
            switch (command.Command)
            {
                case SocketCommandType.EstablishConnectionRequest:
                    try
                    {
                        var options = EstablishConnectionOptions.Parse(command.Data);
                        // Not offered to peers: their sockets watch another identity's drives, where they write nothing as a device
                        options.ApplyTo(deviceSocket, odinContext.PermissionsContext, ownTokenId: null);
                    }
                    catch (Exception e) when (e is OdinSecurityException or OdinClientException)
                    {
                        var error = $"[Command:{command.Command}] {e.Message}";
                        await SendErrorMessageAsync(deviceSocket, error, cancellationToken);
                        throw new CloseWebSocketException();
                    }

                    // This socket is to another identity's server; only the device's own server's
                    // STUN names matter, so none are sent here.
                    var response = new EstablishConnectionResponse { StunUrls = null };
                    await SendMessageAsync(
                        deviceSocket,
                        OdinSystemSerializer.Serialize(response),
                        encrypt: true,
                        cancellationToken);
                    break;

                case SocketCommandType.Ping:
                    await SendMessageAsync(
                        deviceSocket,
                        OdinSystemSerializer.Serialize(new { NotificationType = ClientNotificationType.Pong }),
                        encrypt: true,
                        cancellationToken);
                    break;

                default:
                    await SendErrorMessageAsync(deviceSocket, "Invalid command", cancellationToken);
                    break;
            }
        }

        private async Task<IOdinContext> HandleAuthentication(string clientAuthToken64, IOdinContext currentOdinContext, int apiVersion)
        {
            if (ClientAuthenticationToken.TryParse(clientAuthToken64, out var clientAuthToken))
            {
                if (clientAuthToken.ClientTokenType != ClientTokenType.PeerNotificationSubscriber)
                {
                    throw new OdinSecurityException("Invalid Client Token Type");
                }

                // authToken comes from ICR, not the app registration
                // because it's a caller wanting to get peer app notifications
                var cached = await _peerAppNotificationService.GetDotYouContext(clientAuthToken, currentOdinContext);
                if (null == cached)
                {
                    throw new OdinSecurityException("Invalid Client Token");
                }

                // A copy: the context is the token's cached one, which every socket on the token shares.
                // Setting the auth context on it would make the next socket on the token fail with
                // "Cannot reset auth context" until the entry expires.
                var ctx = cached.Clone();
                ctx.SetAuthContext("websocket-peer-app-subscriber-token");
                ctx.SetApiVersion(apiVersion);
                return ctx;
            }

            throw new OdinSecurityException("No token provided");
        }
    }
}
