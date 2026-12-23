#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.Apps;
using Odin.Services.Authorization.Acl;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Peer.Encryption;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Drives.Management;

namespace Odin.Services.AppNotifications.WebSocket;

public class ClientDriveNotification
{
    public TargetDrive? TargetDrive { get; set; }
    public SharedSecretEncryptedFileHeader? Header { get; set; }
    public SharedSecretEncryptedFileHeader? PreviousServerFileHeader { get; set; }

    /// <summary>
    /// The file, for a socket that asked for <see cref="FileResultShape.Minimal"/> (instead of <see cref="Header"/>)
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileRef? FileRef { get; set; }

    /// <summary>
    /// The file as it was before a delete, for a socket that asked for <see cref="FileResultShape.Minimal"/>
    /// (instead of <see cref="PreviousServerFileHeader"/>)
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileRef? PreviousFileRef { get; set; }

    /// <summary>
    /// A drive event in <paramref name="shape"/>, its key headers encrypted for <paramref name="deviceOdinContext"/>.
    /// A context without a shared secret gets neither headers nor refs. The headers are the event's, shared by
    /// every socket, so they are never changed here.
    /// </summary>
    /// <param name="callerShares">On a Private Share drive, a member's live shares on the file, the one they read it
    /// through first (section 6).</param>
    public static ClientDriveNotification For(FileResultShape shape, IOdinContext? deviceOdinContext, StorageDrive? drive,
        ServerFileHeader? header, ServerFileHeader? previousHeader, IReadOnlyList<DriveAclIndexRecord>? callerShares = null)
    {
        var notification = new ClientDriveNotification { TargetDrive = drive?.TargetDriveInfo };
        if (deviceOdinContext?.PermissionsContext?.SharedSecretKey == null)
        {
            return notification;
        }

        if (shape == FileResultShape.Minimal)
        {
            notification.FileRef = header == null ? null : FileRef.FromHeader(header, deviceOdinContext);
            notification.PreviousFileRef = previousHeader == null ? null : FileRef.FromHeader(previousHeader, deviceOdinContext);
            return notification;
        }

        notification.Header = DriveFileUtility.CreateClientFileHeader(header, drive, deviceOdinContext, callerShares: callerShares);
        notification.PreviousServerFileHeader = DriveFileUtility.CreateClientFileHeader(previousHeader, drive, deviceOdinContext,
            callerShares: callerShares);

        if (shape == FileResultShape.NoContent)
        {
            WithoutContent(notification.Header);
            WithoutContent(notification.PreviousServerFileHeader);
        }

        return notification;
    }

    // The client header's AppData is the event's own instance, so it is replaced by a copy, not emptied
    private static void WithoutContent(SharedSecretEncryptedFileHeader? clientHeader)
    {
        if (clientHeader?.FileMetadata?.AppData != null)
        {
            clientHeader.FileMetadata.AppData = clientHeader.FileMetadata.AppData.WithoutContent();
        }
    }
}

/// <summary>
/// One drive event, as the message each socket gets in the shape it asked for. A minimal socket's message does not
/// depend on the socket (no key header in it), so it is built once per event; full and noContent carry a key header
/// encrypted for each socket. <paramref name="previousHeader"/> is set only for a delete (the publisher sees to that).
/// A socket gets the event only if it may read the file (<see cref="VisibleToAsync"/>).  <paramref name="drive"/> is the
/// file's, null when it is gone.
/// </summary>
public sealed class DriveEventMessage(
    ClientNotificationType notificationType,
    StorageDrive? drive,
    ServerFileHeader? header,
    ServerFileHeader? previousHeader)
{
    // A minimal event leaves out what it does not carry (the headers, an absent ref) instead of sending null;
    // full and noContent keep their nulls, as clients have always had them
    private static readonly JsonSerializerOptions MinimalOptions = new(OdinSystemSerializer.JsonSerializerOptions!)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string?[] _minimalJson = new string?[4];

    /// <summary>
    /// Whether <paramref name="socket"/> may read the file, by the read rule a query applies
    /// (<see cref="IDriveAclAuthorizationService.CallerMayReadAsync"/>), whatever the result shape. Drive read, checked at the
    /// handshake, is not enough: a file's ACL can exclude a reader of its drive. A delete is checked against the
    /// file as it was, since the deleted header no longer says who could read it (it keeps the key header).
    /// Unlike a query, this doesn't leave out an encrypted file the socket holds no storage key for.  On a drive that blocks
    /// enumeration only a caller who may list it hears of its files: an event would hand everyone else each new file's
    /// address (a WebDrop drop's unique id) without their having been given it.
    /// </summary>
    public Task<bool> VisibleToAsync(DeviceSocket socket, IDriveAclAuthorizationService aclService)
    {
        var (current, previous) = HeadersFor(socket.DeviceOdinContext);
        return MayReadAsync(socket.DeviceOdinContext, previous ?? current, aclService);
    }

    private async Task<bool> MayReadAsync(IOdinContext? deviceOdinContext, ServerFileHeader? file,
        IDriveAclAuthorizationService aclService) =>
        MayHearOf(deviceOdinContext) && await aclService.CallerMayReadAsync(drive, file, deviceOdinContext!);

    /// <summary>
    /// Whether the socket may hear of the drive's files at all: on a drive that blocks enumeration only a caller who may
    /// list it; with no drive to ask (it is gone), only the owner, the owner's apps and the server.
    /// </summary>
    private bool MayHearOf(IOdinContext? deviceOdinContext) =>
        deviceOdinContext != null &&
        (drive?.MayBeListedBy(deviceOdinContext.Caller) ?? DriveAclAuthorizationService.PassesEveryAcl(deviceOdinContext.Caller));

    /// <summary>
    /// The event's headers as <paramref name="deviceOdinContext"/> gets them: on a Server Share drive a deposit its request
    /// can open is the server's own file to it, as a read would have converted it (<see cref="Deposits.ConvertedOnServerShare"/>).
    /// Copies, never written: the event's headers are shared by every socket.
    /// </summary>
    private (ServerFileHeader? Header, ServerFileHeader? Previous) HeadersFor(IOdinContext? deviceOdinContext) =>
        (OpenedFor(header, deviceOdinContext), OpenedFor(previousHeader, deviceOdinContext));

    private ServerFileHeader? OpenedFor(ServerFileHeader? stored, IOdinContext? deviceOdinContext)
    {
        if (stored == null || deviceOdinContext == null || !Deposits.IsDeposit(stored) ||
            !ZkDriveFiles.ServerOpensDepositsFor(drive, deviceOdinContext))
        {
            return stored;
        }

        // The same for every device holding the drive key, so opened once per event; a failure is the device's to retry
        if (_opened?.TryGetValue(stored, out var opened) == true)
        {
            return opened;
        }

        if (Deposits.ConvertedOnServerShare(drive, [stored], deviceOdinContext) is not [var (_, keyHeader)])
        {
            return stored;
        }

        opened = new ServerFileHeader { EncryptedKeyHeader = keyHeader, FileMetadata = stored.FileMetadata, ServerMetadata = stored.ServerMetadata };
        (_opened ??= new Dictionary<ServerFileHeader, ServerFileHeader>(ReferenceEqualityComparer.Instance))[stored] = opened;
        return opened;
    }

    // Only for an event carrying a deposit that opened: what a device holding the drive key gets of it
    private Dictionary<ServerFileHeader, ServerFileHeader>? _opened;

    /// <summary>
    /// A dispatcher's drive event, sent to each of its <paramref name="sockets"/> on the drive that gets it (#1966): when
    /// the drive can't be read, every one of them misses it and is aborted, so each reconnects and catches up; when one
    /// socket's message can't be built, that socket alone (<see cref="TryMessageForAsync"/>).  A socket carrying several
    /// apps gets it once, with the apps it is for (<see cref="MessageForAppsAsync"/>); the others, with none.
    /// </summary>
    /// <param name="writerTokenId">The token of the request that made the write, which an app on a socket that added
    /// apps may have asked not to hear (the dispatcher leaves out a socket of one app itself)</param>
    public static async Task PublishAsync(Guid driveId, ClientNotificationType notificationType, ServerFileHeader? header,
        ServerFileHeader? previousHeader, IReadOnlyList<DeviceSocket> sockets, IDriveManager driveManager,
        IDriveAclAuthorizationService aclService, Func<DeviceSocket, string, IReadOnlyList<Guid>?, Task> send, ILogger logger,
        Guid? writerTokenId = null)
    {
        DriveEventMessage driveEvent;
        try
        {
            var drive = await driveManager.GetDriveAsync(driveId);
            driveEvent = new DriveEventMessage(notificationType, drive, header, previousHeader);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Drive event for drive {driveId}: {error}", driveId, e.Message);
            foreach (var deviceSocket in sockets)
            {
                deviceSocket.Abort(logger, "drive event could not be prepared", e);
            }

            return;
        }

        foreach (var deviceSocket in sockets)
        {
            if (await driveEvent.TryMessageForAsync(deviceSocket, driveId, writerTokenId, aclService, logger) is { } message)
            {
                await send(deviceSocket, message.Json, message.AppIds);
            }
        }
    }

    /// <summary>
    /// <see cref="MessageForAsync"/>, or on a socket that added apps <see cref="MessageForAppsAsync"/>, for a dispatcher's
    /// loop: when the message can't be built, that socket alone misses the event and is aborted, so its client reconnects
    /// and catches up, and the others still get it (#1966).
    /// </summary>
    private async Task<(string Json, IReadOnlyList<Guid>? AppIds)?> TryMessageForAsync(DeviceSocket socket, Guid driveId,
        Guid? writerTokenId, IDriveAclAuthorizationService aclService, ILogger logger)
    {
        try
        {
            if (socket.NamesApps)
            {
                return await MessageForAppsAsync(socket.ResultShape, socket.AppsHearing(driveId, writerTokenId), aclService);
            }

            return await MessageForAsync(socket, aclService) is { } json ? (json, null) : null;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Drive event for socket {key}: {error}", socket.Key, e.Message);
            socket.Abort(logger, "drive event could not be prepared", e);
            return null;
        }
    }

    /// <summary>
    /// The message for <paramref name="socket"/>, or null when it doesn't get this event.  On a Private Share drive a
    /// member's socket is judged by their share, not the event's headers alone (docs/selective-share-pr3-plan.md,
    /// section 9): the file with their share's key while they may read it, and once a share naming them ends, the
    /// tombstone their sync gets (section 8).  Every other socket: <see cref="VisibleToAsync"/>, then <see cref="JsonFor"/>.
    /// </summary>
    // Read once: a handshake may change them while this runs, and the cached message must be what was built
    public Task<string?> MessageForAsync(DeviceSocket socket, IDriveAclAuthorizationService aclService) =>
        MessageForAsync(socket.ResultShape, socket.DeviceOdinContext, aclService);

    private async Task<string?> MessageForAsync(FileResultShape shape, IOdinContext? deviceOdinContext,
        IDriveAclAuthorizationService aclService)
    {
        var headers = HeadersFor(deviceOdinContext);
        var (current, previous) = headers;
        var file = previous ?? current;
        if (!MayHearOf(deviceOdinContext))
        {
            return null;
        }

        var shares = file?.FileMetadata?.File == null
            ? null
            : await aclService.FilesSharedWithCallerAsync(drive, [file], deviceOdinContext!);
        if (shares == null)
        {
            return await MayReadAsync(deviceOdinContext, file, aclService) ? JsonFor(shape, deviceOdinContext, headers) : null;
        }

        if (await aclService.CallerMayReadAsync(drive, file!, deviceOdinContext!, shares))
        {
            return Json(notificationType, ClientDriveNotification.For(shape, deviceOdinContext, drive, current,
                previous, shares.LiveRowsOf(file!.FileMetadata.File.FileId)), shape);
        }

        // From the header as it is now: a change that ended the share announces its own time, which a client goes by
        return DriveStorageServiceBase.NoLongerSharedViewOf(current ?? file!, shares) is { } noLongerShared
            ? Json(ClientNotificationType.FileDeleted, ClientDriveNotification.For(shape, deviceOdinContext, drive,
                noLongerShared, null), shape)
            : null;
    }

    /// <summary>
    /// On a socket carrying several apps, the event once, naming every one of <paramref name="apps"/> that would get it on a
    /// socket of its own (<see cref="MessageForAsync"/>), whatever their order: one that can't open the file's key (it
    /// reads the drive only as anyone may, without the key) misses it rather than the socket being aborted for all of
    /// them.  The message is the first named app's, a holder of the drive's key first: they share the socket's secret,
    /// and its client holds each of their tokens.  Null when none of them gets it.
    /// </summary>
    private async Task<(string Json, IReadOnlyList<Guid>? AppIds)?> MessageForAppsAsync(FileResultShape shape,
        IReadOnlyList<SocketApp> apps, IDriveAclAuthorizationService aclService)
    {
        string? json = null;
        var appIds = new List<Guid>();
        // An app holding the drive's key first: the message is built with the most it opens (a deposit on a Server Share
        // drive is opened only for a holder of the key), never with less than any app named gets on its own
        IEnumerable<SocketApp> ordered = apps.Count < 2
            ? apps
            : apps.OrderByDescending(a => drive != null && a.Context?.PermissionsContext?.HoldsDriveStorageKey(drive.Id) == true);
        foreach (var app in ordered)
        {
            if (app.AppId is not { } appId)
            {
                continue;
            }

            string? message;
            try
            {
                message = await MessageForAsync(shape, app.Context, aclService);
            }
            catch (OdinSecurityException)
            {
                continue;
            }

            if (message != null)
            {
                json ??= message;
                appIds.Add(appId);
            }
        }

        return json == null ? null : (json, appIds);
    }

    private static string Json(ClientNotificationType type, ClientDriveNotification notification, FileResultShape shape) =>
        OdinSystemSerializer.Serialize(new
        {
            NotificationType = type,
            Data = shape == FileResultShape.Minimal
                ? OdinSystemSerializer.Serialize(notification, MinimalOptions)
                : OdinSystemSerializer.Serialize(notification)
        });

    private string JsonFor(FileResultShape shape, IOdinContext? deviceOdinContext,
        (ServerFileHeader? Header, ServerFileHeader? Previous) headers)
    {
        var shared = shape == FileResultShape.Minimal && deviceOdinContext?.PermissionsContext?.SharedSecretKey != null;
        // One message per what FileRef.FromHeader varies on: versionUpdated (DriveFileUtility.AnswersVersionUpdated) and the
        // local version tag, which another identity's socket doesn't get (PeerAuthContexts.IsAnotherIdentity)
        var slot = !shared ? 0
            : (DriveFileUtility.AnswersVersionUpdated(deviceOdinContext!) ? 1 : 0) + (PeerAuthContexts.IsAnotherIdentity(deviceOdinContext!) ? 2 : 0);
        if (shared && _minimalJson[slot] != null)
        {
            return _minimalJson[slot]!;
        }

        var notification = ClientDriveNotification.For(shape, deviceOdinContext, drive, headers.Header, headers.Previous);
        var json = Json(notificationType, notification, shape);

        if (shared)
        {
            _minimalJson[slot] = json;
        }

        return json;
    }
}
