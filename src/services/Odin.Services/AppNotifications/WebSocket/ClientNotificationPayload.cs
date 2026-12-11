using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Odin.Services.AppNotifications.WebSocket;

public class ClientNotificationPayload
{
    public bool IsEncrypted { get; set; }

    public string Payload { get; set; }

    /// <summary>
    /// On a socket that added apps (<see cref="SocketCommandType.AddAppTokens"/>), the apps the message is for: a drive
    /// event's, every app on the socket that may read the file, so it is sent once.  Null on any other socket, and for a
    /// message that isn't any app's (e.g. a connection request, an error).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid> AppIds { get; set; }
}
