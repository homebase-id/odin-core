using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Odin.Core.Identity;
using Odin.Services.AppNotifications.ClientNotifications;

namespace Odin.Services.AppNotifications.WebSocket;

public class EstablishConnectionResponse : IClientNotification
{
    public ClientNotificationType NotificationType { get; } = ClientNotificationType.DeviceHandshakeSuccess;
    public Guid NotificationTypeId { get; }

    /// <summary>
    /// The STUN URLs this device should put into its ICE servers, all of them, as given: its own
    /// server's names, which are not necessarily the identity name (docs/stun.md). Opaque to the
    /// client; refreshed on every connect, which is how a cluster change reaches devices without
    /// an extra call. Null on a peer socket, where the server is another identity's.
    /// </summary>
    public IReadOnlyList<string> StunUrls { get; init; }

    /// <summary>
    /// Whether this server takes <see cref="SocketCommandType.AddAppTokens"/>, so a client opens one socket for all its
    /// apps; one that doesn't know it answers an unknown command with an error.  Only on an app's socket.
    /// </summary>
    public bool AddsAppTokens { get; init; }

    /// <summary>
    /// The grants of the app the socket opened with, left out as <see cref="AppGrants.AnswerTo"/> says when the client
    /// sent their version (<see cref="EstablishConnectionOptions.KnownGrantsVersion"/>).  Only on an app's socket.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppGrants Grants { get; init; }

    public string GetClientData()
    {
        return "";
    }
}
