using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives;

namespace Odin.Services.AppNotifications.WebSocket;

#nullable enable

/// <summary>
/// An app on a socket: the one it opened with, or one it added (<see cref="SocketCommandType.AddAppTokens"/>).  An added
/// app's <paramref name="Context"/> is its own token's, with the socket's shared secret, which every message on the socket
/// is encrypted with.
/// </summary>
/// <param name="ExcludedWriterTokenId">The app's token, when it asked not to hear its own writes; null for all writes</param>
/// <param name="Token">The app's token, which its context is resolved from again when its grants change</param>
/// <param name="GrantsVersion">The version of the grants the client was last given (<see cref="AppGrants.GrantsVersion"/>)</param>
public sealed record SocketApp(Guid? AppId, IOdinContext? Context, IReadOnlyList<Guid> Drives, Guid? ExcludedWriterTokenId,
    ClientAuthenticationToken? Token = null, string? GrantsVersion = null);

/// <summary>
/// <see cref="SocketCommandType.AddAppTokens"/>: apps an app socket carries besides the one it opened with, so one socket
/// serves all of a device's apps.
/// </summary>
public class AddAppTokensRequest
{
    public List<AddedAppOptions> Apps { get; set; } = [];

    /// <summary>Malformed JSON is the client's error (InvalidQuery), not the server's</summary>
    public static AddAppTokensRequest Parse(string data) =>
        EstablishConnectionOptions.ParseCommandData<AddAppTokensRequest>(data, "Invalid app tokens");
}

/// <summary>
/// One app to add: its token, and the drives and own-writes option it would give at its own handshake
/// (<see cref="EstablishConnectionOptions"/>).  What drive events describe their file with is the socket's.
/// </summary>
public class AddedAppOptions
{
    /// <summary>The app's <c>ClientAuthenticationToken</c>, as its bearer route takes it (base64)</summary>
    public string? Token { get; set; }

    /// <summary>
    /// Proof the client holds the app's shared secret, as every request of the app's does: the socket's own token id (the
    /// <c>ClientAuthenticationToken</c> id it opened with), as a lowercase GUID string in UTF-8, encrypted with this app's
    /// shared secret.  The token alone adds no app.
    /// </summary>
    public SharedSecretEncryptedPayload? SharedSecretProof { get; set; }

    public List<TargetDrive> Drives { get; set; } = [];

    public bool ExcludeOwnWrites { get; set; }

    /// <summary>The app's <see cref="AppGrants.GrantsVersion"/> the client holds, so an unchanged app's grants are left out</summary>
    public string? KnownGrantsVersion { get; set; }
}

/// <summary>The answer to <see cref="SocketCommandType.AddAppTokens"/>: one result per app asked for, in its order</summary>
public class AppTokensAddedResponse : IClientNotification
{
    public ClientNotificationType NotificationType { get; } = ClientNotificationType.AppTokensAdded;
    public Guid NotificationTypeId { get; }

    public List<AddedAppResult> Apps { get; init; } = [];

    public string GetClientData() => "";
}

/// <param name="AppId">The app the token is for; null when the token was refused before that was known</param>
/// <param name="Error">Why the app was not added; null when it was</param>
/// <param name="Grants">The added app's grants (<see cref="AppGrants.AnswerTo"/>); null when it was not added</param>
public sealed record AddedAppResult(
    Guid? AppId,
    string? Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AppGrants? Grants = null);
