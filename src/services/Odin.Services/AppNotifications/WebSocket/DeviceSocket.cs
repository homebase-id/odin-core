using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nito.AsyncEx;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Services.Base;
using Odin.Services.Drives;

namespace Odin.Services.AppNotifications.WebSocket;

#nullable enable

public class EstablishConnectionOptions
{
    public List<TargetDrive> Drives { get; set; } = new();

    /// <summary>
    /// What each drive event describes its file with. When null, <see cref="FileResultShape.Full"/>: the full
    /// header, as before this option existed.
    /// </summary>
    public FileResultShape? ResultShape { get; set; }

    /// <summary>
    /// When true, the socket gets no drive events for writes made by a request with its own token: a client that
    /// applies its writes locally need not hear them back. That includes what the same request changed on the side
    /// (e.g. the transfer history an upload starts). Writes by any other token, files and receipts arriving from
    /// peers, and the server's later work (e.g. the outbox's delivery updates, reaction previews) still arrive.
    /// Sockets sharing one token (e.g. two tabs of an app) also miss each other's writes.
    /// </summary>
    public bool ExcludeOwnWrites { get; set; }

    /// <summary>The opening app's <see cref="AppGrants.GrantsVersion"/> the client holds</summary>
    public string? KnownGrantsVersion { get; set; }

    /// <summary>
    /// What both socket handshakes take from these options: the drives, each of which the caller must be able to read
    /// (OdinSecurityException otherwise), the shape (OdinClientException when unknown) and whose writes to leave
    /// out. <paramref name="ownTokenId"/> is the connection's own token, null where it has none to exclude (a peer);
    /// asking to exclude own writes there is an OdinClientException. Nothing is set on the socket unless all of it
    /// is valid.
    /// </summary>
    public void ApplyTo(DeviceSocket socket, PermissionContext permissions, Guid? ownTokenId)
    {
        var drives = ReadableDrives(Drives, permissions);

        if (ExcludeOwnWrites && ownTokenId == null)
        {
            throw new OdinClientException("excludeOwnWrites is not available on this connection", OdinClientErrorCode.InvalidQuery);
        }

        // The shape first: drives are what route events to the socket, so the rest is in place by then
        socket.ResultShape = FileResultShapes.Resolve(ResultShape, whenAbsent: FileResultShape.Full);
        socket.Opener = socket.Opener with { ExcludedWriterTokenId = ExcludeOwnWrites ? ownTokenId : null, Drives = drives };
    }

    /// <summary>The drives' ids, each of which <paramref name="permissions"/> must be able to read (OdinSecurityException otherwise)</summary>
    internal static List<Guid> ReadableDrives(IEnumerable<TargetDrive?>? drives, PermissionContext permissions)
    {
        var ids = new List<Guid>();
        foreach (var td in drives ?? [])
        {
            if (td == null)
            {
                throw new OdinClientException("A drive is missing", OdinClientErrorCode.InvalidQuery);
            }

            permissions.AssertCanReadDrive(td.Alias);
            ids.Add(td.Alias);
        }

        return ids;
    }

    /// <summary>
    /// The handshake's options; malformed JSON (e.g. an unknown resultShape name) is the client's error
    /// (InvalidQuery), not the server's
    /// </summary>
    public static EstablishConnectionOptions Parse(string data) =>
        ParseCommandData<EstablishConnectionOptions>(data, "Invalid connection options");

    /// <summary>A command's data; malformed JSON is the client's error (InvalidQuery), named <paramref name="what"/></summary>
    internal static T ParseCommandData<T>(string? data, string what) where T : new()
    {
        if (data == null)
        {
            throw new OdinClientException($"{what}: no data", OdinClientErrorCode.InvalidQuery);
        }

        try
        {
            return OdinSystemSerializer.Deserialize<T>(data) ?? new T();
        }
        catch (JsonException e)
        {
            throw new OdinClientException($"{what}: {e.Message}", OdinClientErrorCode.InvalidQuery);
        }
    }
}

public class DeviceSocket
{
    /// <summary>
    /// How long a send may take, waiting for the socket's lock included. Past it the socket is aborted, so it must
    /// allow a slow but healthy client to take a burst of events (#1966)
    /// </summary>
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private readonly AsyncLock _lock = new();

    public Guid Key { get; init; }
    public System.Net.WebSockets.WebSocket? Socket { get; init; }

    /// <summary>
    /// What the socket opened with: its context, and its app if any (see <see cref="AddedApps"/> for the others).  Replaced
    /// whole, never changed in place, so a reader sees one handshake's or one change of grants' state, never a mix.
    /// </summary>
    public SocketApp Opener
    {
        get => Volatile.Read(ref _opener);
        set => Volatile.Write(ref _opener, value);
    }

    private SocketApp _opener = new(null, null, [], null);

    public IOdinContext? DeviceOdinContext => Opener.Context;

    /// <summary>App-scoped notifications (e.g. live relay data) go only to sockets carrying the matching app</summary>
    public Guid? AppId => Opener.AppId;

    public IReadOnlyList<Guid> Drives => Opener.Drives;

    /// <summary>
    /// Held while the apps on the socket are compared and replaced, and until a handshake's or an added app's answer is
    /// queued, so a change of grants is sent after the answer that gave the grants it changes
    /// </summary>
    public AsyncLock AppsLock { get; } = new();

    /// <summary>
    /// The app it opened with is no longer authorized: nothing is routed to it or run on it any more, but the message
    /// that tells it so before it is closed
    /// </summary>
    public bool Closing => Volatile.Read(ref _closing);

    private bool _closing;

    public void MarkClosing() => Volatile.Write(ref _closing, true);

    /// <summary>
    /// True once the socket's handshake gave it a context with a shared secret, which encrypted messages need
    /// </summary>
    public bool HasSharedSecret => DeviceOdinContext?.PermissionsContext?.SharedSecretKey != null;

    /// <summary>
    /// What drive events sent to this socket describe their file with, as the socket asked at its handshake
    /// </summary>
    public FileResultShape ResultShape { get; set; } = FileResultShape.Full;

    /// <summary>
    /// The token whose drive writes this socket does not get, as it asked at its handshake; null for all writes
    /// </summary>
    public Guid? ExcludedWriterTokenId => Opener.ExcludedWriterTokenId;

    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>How many apps a socket carries at most, the one it opened with included</summary>
    public const int MaxApps = 16;

    /// <summary>
    /// The apps this app socket added besides the one it opened with (<see cref="SocketCommandType.AddAppTokens"/>), each
    /// with its own permissions, all under the socket's shared secret.  Replaced whole, never changed in place, so a
    /// dispatcher reading it while apps are added sees the list before or after.
    /// </summary>
    public IReadOnlyList<SocketApp> AddedApps
    {
        get => Volatile.Read(ref _addedApps);
        set
        {
            // Naming first: a dispatcher that sees an added app on the socket must see it names apps
            NamesApps |= value.Count > 0;
            Volatile.Write(ref _addedApps, value);
        }
    }

    private IReadOnlyList<SocketApp> _addedApps = [];

    /// <summary>
    /// Whether this socket's messages name the apps they are for (<see cref="ClientNotificationPayload.AppIds"/>): from
    /// the first app it adds on, even if every added app is taken off again, so a socket that never adds one gets the
    /// messages it always has, and one that did never gets a message for its own app without the app named.
    /// </summary>
    public bool NamesApps { get; private set; }

    /// <summary>
    /// Every app on the socket, the one it opened with first (with no context before its handshake).  Built on each call:
    /// the paths every event takes ask <see cref="Hears"/> and <see cref="Carries"/> instead.
    /// </summary>
    public IEnumerable<SocketApp> Apps => [Opener, .. AddedApps];

    /// <summary>
    /// The apps on this socket that get <paramref name="driveId"/>'s events: subscribed to it, less the one whose own
    /// token made the write when it asked not to hear its own writes (<paramref name="writerTokenId"/>)
    /// </summary>
    public List<SocketApp> AppsHearing(Guid driveId, Guid? writerTokenId) =>
        Apps.Where(app => GetsEventsOf(app.Drives, app.ExcludedWriterTokenId, driveId, writerTokenId)).ToList();

    /// <summary>Whether any app on the socket gets <paramref name="driveId"/>'s events (<see cref="AppsHearing"/>), with no list built</summary>
    public bool Hears(Guid driveId, Guid? writerTokenId)
    {
        if (Closing)
        {
            return false;
        }

        var opener = Opener;
        if (GetsEventsOf(opener.Drives, opener.ExcludedWriterTokenId, driveId, writerTokenId))
        {
            return true;
        }

        foreach (var app in AddedApps)
        {
            if (GetsEventsOf(app.Drives, app.ExcludedWriterTokenId, driveId, writerTokenId))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether <paramref name="appId"/> is on this socket</summary>
    public bool Carries(Guid appId)
    {
        if (Closing)
        {
            return false;
        }

        if (AppId == appId)
        {
            return true;
        }

        foreach (var app in AddedApps)
        {
            if (app.AppId == appId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The app on this socket with <paramref name="appId"/>, or null</summary>
    public SocketApp? AppOf(Guid appId) => Apps.FirstOrDefault(app => app.AppId == appId);

    private static bool GetsEventsOf(IReadOnlyList<Guid> drives, Guid? excludedWriterTokenId, Guid driveId, Guid? writerTokenId) =>
        drives.Contains(driveId) && (excludedWriterTokenId == null || excludedWriterTokenId != writerTokenId);

    //

    public async Task SendMessageAsync(string json, CancellationToken cancellationToken = default)
    {
        await InternalSendAsync(json, cancellationToken);
    }

    //

    /// <summary>
    /// Sends without waiting for the send. A send that fails or times out aborts the socket: the message is lost,
    /// and the client learns it missed something only by reconnecting, which then catches it up (#1966).
    /// </summary>
    public Task FireAndForgetAsync(string json, ILogger logger, CancellationToken cancellationToken = default)
    {
        // Fire and forget, so NO await here:
        InternalSendAsync(json, cancellationToken).ContinueWith(
            t => Abort(logger, t.IsCanceled ? "send timed out or was cancelled" : "send failed", t.Exception?.GetBaseException()),
            TaskContinuationOptions.NotOnRanToCompletion);

        return Task.CompletedTask;
    }

    //

    /// <summary>
    /// Drops the connection when a message can't be delivered to it, so the client reconnects and catches up instead
    /// of never learning it missed the message. An abort, not a close: a close frame would queue behind a stuck send.
    /// The connection's receive loop then removes the socket. Safe to call more than once.
    /// </summary>
    public void Abort(ILogger logger, string reason, Exception? exception = null)
    {
        logger.LogInformation("WebSocket {key}: undeliverable message ({reason}: {error}); aborting it so the client reconnects",
            Key, reason, exception?.Message ?? "-");
        Socket?.Abort();
    }

    //

    private async Task InternalSendAsync(string message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(Socket);
        ArgumentNullException.ThrowIfNull(message);

        using var timeoutCts = new CancellationTokenSource(Timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var linkedToken = linkedCts.Token;

        using (await _lock.LockAsync(linkedToken))
        {
            var jsonBytes = message.ToUtf8ByteArray();
            await Socket.SendAsync(
                buffer: new ArraySegment<byte>(jsonBytes, 0, jsonBytes.Length),
                messageType: WebSocketMessageType.Text,
                messageFlags: GetMessageFlags(endOfMessage: true, compressMessage: true),
                cancellationToken: linkedToken);
        }
    }

    //

    private static WebSocketMessageFlags GetMessageFlags(bool endOfMessage, bool compressMessage)
    {
        var flags = WebSocketMessageFlags.None;

        if (endOfMessage)
        {
            flags |= WebSocketMessageFlags.EndOfMessage;
        }

        if (!compressMessage)
        {
            flags |= WebSocketMessageFlags.DisableCompression;
        }

        return flags;
    }

    //
}