namespace Odin.Services.AppNotifications.WebSocket;

public enum ClientNotificationType
{
    /// <summary>
    /// Indicates the device handshake complete and it will receive notifications
    /// </summary>
    DeviceHandshakeSuccess = 1,
    Pong = 2,
    FileAdded = 101,
    FileDeleted = 202,
    FileModified = 303,
    ConnectionRequestReceived = 505,
    DeviceConnected = 606,
    DeviceDisconnected = 707,
    ConnectionRequestAccepted = 808,
    InboxItemReceived = 909,
    NewFollower = 1001,
    StatisticsChanged = 1002,
    ReactionContentAdded = 2003,
    ReactionContentDeleted = 2004,
    AllReactionsByFileDeleted = 2005,
    AppNotificationAdded = 3001,
    IntroductionsReceived = 4001,
    IntroductionAccepted = 4002,
    ConnectionFinalized = 4003,
    /// <summary>
    /// A connected identity read a drive via the temporal (time-boxed) read API.
    /// </summary>
    TemporalDriveAccessed = 5001,
    /// <summary>
    /// An existing connection's state changed (disconnect/block/unblock) or a circle was granted/revoked to it.
    /// </summary>
    ConnectionChanged = 5002,
    /// <summary>
    /// A circle definition was created, updated, deleted, enabled, or disabled.
    /// </summary>
    CircleDefinitionChanged = 5003,
    /// <summary>
    /// One of the public, static-file artifacts derived from profile attributes (sitedata.json,
    /// public_image.json, public_profile.json) was republished.
    /// </summary>
    PublicProfileContentPublished = 5004,
    /// <summary>
    /// A review recorded circle enrollments that only the receiving app can complete.  A hint to call
    /// connections/enrollments/process (or send the ProcessEnrollments socket command) while it is
    /// running; the queue is durable, so missing this costs only time.
    /// </summary>
    PendingEnrollmentsAwaiting = 5005,
    /// <summary>
    /// How a file or an update sent from the transient drive to a peer went: delivered, refused, or retrying.  Only to
    /// the app that sent it (or the owner's own client); see PeerSendResultNotification.
    /// </summary>
    PeerSendResult = 5006,
    /// <summary>
    /// An opaque live-relay data point (e.g. live GPS) pushed by a connected identity to an app.
    /// Carries the sending identity, a channel key, the opaque blob, and the server-received time.
    /// </summary>
    LiveRelay = 6001,
    /// <summary>
    /// The answer to the AddAppTokens socket command: which apps the socket now carries, and why any was not added.
    /// </summary>
    AppTokensAdded = 7001,
    /// <summary>
    /// An app's grants on the socket changed (<see cref="AppGrants"/>, in full), naming the app; or the app was taken off it.
    /// </summary>
    AppGrantsChanged = 7002,
    /// <summary>
    /// Indicates the notification doesnt need this value.  Note: this implies we might be able to dorp this field all together
    /// </summary>
    Unused = 8001,
    Error = 0xBADBEEF,
    AuthenticationError = 403
    
}