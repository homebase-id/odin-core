namespace Odin.Services.AppNotifications.WebSocket;

public class SocketCommand
{
    public SocketCommandType Command { get; set; }

    public string Data { get; set; }

    /// <summary>
    /// On a socket that added apps (<see cref="SocketCommandType.AddAppTokens"/>), the app the command is for: processing a
    /// drive's inbox or the enrollments runs as that app.  Null for the app the socket opened with.
    /// </summary>
    public System.Guid? AppId { get; set; }
}

public enum SocketCommandType
{
    EstablishConnectionRequest = 001,
    ProcessTransitInstructions = 111,
    ProcessInbox = 222,
    ProcessEnrollments = 333,

    /// <summary>
    /// Adds other apps to an app socket, each by its token, so one socket serves all of a device's apps
    /// (<see cref="AddAppTokensRequest"/>); answered with <see cref="AppTokensAddedResponse"/>.  An added app's events may
    /// arrive just before that answer: it is on the socket from the moment it is added.
    /// </summary>
    AddAppTokens = 555,
    Ping = 999,
    WhoIsOnline = 444,
}
