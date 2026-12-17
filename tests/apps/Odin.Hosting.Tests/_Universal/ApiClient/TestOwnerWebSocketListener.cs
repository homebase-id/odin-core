using System;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Services.AppNotifications.WebSocket;
using Odin.Services.Authentication.Owner;
using Odin.Services.Base;

namespace Odin.Hosting.Tests._Universal.ApiClient;

public class TestClientNotification
{
    public ClientNotificationType NotificationType { get; set; }
    public string Data { get; set; }
}

public sealed class TestOwnerWebSocketListener
{
    public event Func<TestClientNotification, Task> NotificationReceived;
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private readonly ClientWebSocket _clientWebSocket = new();
    private Task _receivingTask;

    private OwnerAuthTokenContext _authTokenContext;

    public WebSocketState State => _clientWebSocket.State;

    private async Task OnNotificationReceived(TestClientNotification message)
    {
        if (this.NotificationReceived != null)
        {
            await NotificationReceived.Invoke(message);
        }
    }

    /// <param name="startReceiving">False for a client that stops reading after the handshake, so it never answers a close</param>
    public async Task ConnectAsync(OdinId identity, OwnerAuthTokenContext tokenContext, EstablishConnectionOptions options,
        bool startReceiving = true)
    {
        _authTokenContext = tokenContext;

        _clientWebSocket.Options.Cookies = new CookieContainer();

        var cookie = new Cookie(OwnerAuthConstants.CookieName, _authTokenContext.AuthenticationResult.ToString())
        {
            Domain = identity
        };
        _clientWebSocket.Options.Cookies.Add(cookie);
        CancellationTokenSource tokenSource = new CancellationTokenSource();

        //
        // Connect to the socket
        //
        var uri = new Uri($"wss://{identity}:{WebScaffold.HttpsPort}{OwnerApiPathConstants.NotificationsV1}/ws");
        await _clientWebSocket.ConnectAsync(uri, tokenSource.Token);

        //
        // Send a request indicating the drives (handshake1)
        //
        var request = new SocketCommand
        {
            Command = SocketCommandType.EstablishConnectionRequest,
            Data = OdinSystemSerializer.Serialize(options)
        };

        var ssp = SharedSecretEncryptedPayload.Encrypt(
            OdinSystemSerializer.Serialize(request).ToUtf8ByteArray(),
            _authTokenContext.SharedSecret);
        var sendBuffer = OdinSystemSerializer.Serialize(ssp).ToUtf8ByteArray();
        await _clientWebSocket.SendAsync(new ArraySegment<byte>(sendBuffer), WebSocketMessageType.Text, true, tokenSource.Token);

        //
        // Wait for the reply 
        //
        var receiveBuffer = new ArraySegment<byte>(new byte[1024 * 3]);
        var receiveResult = await _clientWebSocket.ReceiveAsync(receiveBuffer, tokenSource.Token);
        if (receiveResult.MessageType != WebSocketMessageType.Text)
        {
            throw new Exception("Did not receive a valid handshake");
        }

        var array = receiveBuffer.Array;
        Array.Resize(ref array, receiveResult.Count);

        // Read as a generic notification: EstablishConnectionResponse.NotificationType is fixed to
        // DeviceHandshakeSuccess, so checking it would pass any first frame, an error included
        var response = DecryptClientNotificationPayload<TestClientNotification>(array);
        if (response.NotificationType != ClientNotificationType.DeviceHandshakeSuccess)
        {
            throw new Exception($"Did not receive a valid handshake: {response.NotificationType} {response.Data}");
        }

        if (startReceiving)
        {
            this.StartReceiving();
        }
    }

    public async Task DisconnectAsync()
    {
        try
        {
            await _cancellationTokenSource.CancelAsync();
            if (_receivingTask != null) // a client connected without receiving has none
            {
                await _receivingTask;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected: the cancel above aborts the pending receive.  Usually that surfaces as a TaskCanceledException, but
            // a cancel landing just as ReceiveAsync starts finds the socket already aborted and throws the base
            // OperationCanceledException("Aborted").  Anything else the receive loop threw still fails the test.
        }
        finally
        {
            _clientWebSocket.Dispose();
        }
    }

    private void StartReceiving()
    {
        _receivingTask = Task.Run(async () =>
        {
            try
            {
                while (_clientWebSocket.State == WebSocketState.Open)
                {
                    var receiveBuffer = new ArraySegment<byte>(new byte[1024 * 4]);

                    // A single logical message can span multiple frames / multiple ReceiveAsync
                    // calls (payloads larger than the buffer). Accumulate until EndOfMessage,
                    // otherwise large notifications get truncated and fail to deserialize.
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult receiveResult;
                    do
                    {
                        receiveResult = await _clientWebSocket.ReceiveAsync(receiveBuffer, _cancellationTokenSource.Token);
                        if (receiveResult.MessageType == WebSocketMessageType.Close)
                        {
                            break;
                        }

                        ms.Write(receiveBuffer.Array!, receiveBuffer.Offset, receiveResult.Count);
                    } while (!receiveResult.EndOfMessage);

                    if (receiveResult.MessageType == WebSocketMessageType.Close)
                    {
                        await _clientWebSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);
                    }
                    else
                    {
                        await OnNotificationReceived(DecryptClientNotificationPayload<TestClientNotification>(ms.ToArray()));
                    }
                }
            }
            catch (WebSocketException e)
            {
                if (e.WebSocketErrorCode != WebSocketError.ConnectionClosedPrematurely) //server killed the connection
                {
                    throw; 
                }
            }
        });
    }

    private T DecryptClientNotificationPayload<T>(byte[] array)
    {
        var json = array.ToStringFromUtf8Bytes();
        var n = OdinSystemSerializer.Deserialize<ClientNotificationPayload>(json);
        if (n.IsEncrypted)
        {
            var decryptedResponse = SharedSecretEncryptedPayload.Decrypt(n.Payload, _authTokenContext.SharedSecret);
            var response = OdinSystemSerializer.Deserialize<T>(decryptedResponse);
            return response;
        }

        return OdinSystemSerializer.Deserialize<T>(n.Payload);
    }
}