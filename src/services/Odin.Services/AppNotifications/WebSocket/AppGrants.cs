using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Odin.Core;
using Odin.Core.Serialization;
using Odin.Services.Apps;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Mediator;
using Odin.Services.Membership.Circles;

namespace Odin.Services.AppNotifications.WebSocket;

#nullable enable

/// <summary>
/// What an app on a socket may do: its permissions, as <c>/auth/context</c> gives them, and the drives and circles it owns.
/// Sent with the socket's handshake for the app that opened it, with each app added (<see cref="AddedAppResult"/>), and in
/// <see cref="ClientNotificationType.AppGrantsChanged"/> whenever they change.
/// </summary>
public sealed class AppGrants
{
    public Guid AppId { get; init; }

    /// <summary>
    /// A hash of <see cref="PermissionContext"/>, <see cref="OwnedDrives"/> and <see cref="OwnedCircles"/>, computed when
    /// answering and stored nowhere; null for an app taken off the socket.  A client that sends it back as
    /// <c>KnownGrantsVersion</c> gets the grants left out while they are the same.
    /// </summary>
    public string? GrantsVersion { get; init; }

    /// <summary>Null when left out (<see cref="AnswerTo"/>)</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RedactedPermissionContext? PermissionContext { get; init; }

    /// <summary>The drives the app owns; null when left out</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<TargetDrive>? OwnedDrives { get; init; }

    /// <summary>The circles the app owns; null when left out</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Guid>? OwnedCircles { get; init; }

    /// <summary>
    /// In <see cref="ClientNotificationType.AppGrantsChanged"/>: the app is no longer authorized (revoked, uninstalled, its
    /// token revoked) and is off the socket, with no grants; the socket of the app that opened it is closed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Removed { get; init; }

    /// <summary>These grants, or only the app and version when the client already has them (<paramref name="knownGrantsVersion"/>)</summary>
    public AppGrants AnswerTo(string? knownGrantsVersion) =>
        knownGrantsVersion != null && knownGrantsVersion == GrantsVersion ? new AppGrants { AppId = AppId, GrantsVersion = GrantsVersion } : this;

    public static AppGrants RemovedFor(Guid appId) => new()
    {
        AppId = appId,
        PermissionContext = new RedactedPermissionContext { PermissionGroups = [] },
        OwnedDrives = [],
        OwnedCircles = [],
        Removed = true
    };

    public string ToNotificationJson() =>
        ClientNotificationJson.Of(ClientNotificationType.AppGrantsChanged, OdinSystemSerializer.Serialize(this));

    /// <summary>
    /// <paramref name="appContext"/>'s grants, each list in a fixed order so equal grants hash alike
    /// </summary>
    public static async Task<AppGrants> OfAsync(Guid appId, IOdinContext appContext, IDriveManager driveManager,
        CircleDefinitionService circleDefinitionService)
    {
        var permissions = new RedactedPermissionContext
        {
            PermissionGroups = appContext.PermissionsContext.Redacted(appContext.Caller.OdinClientContext).PermissionGroups
                .Select(g => new RedactedPermissionGroup
                {
                    PermissionSet = new RedactedPermissionSet { Keys = (g.PermissionSet?.Keys ?? []).Order().ToList() },
                    DriveGrants = (g.DriveGrants ?? [])
                        .OrderBy(d => d.PermissionedDrive.Drive.Alias.Value)
                        .ThenBy(d => d.PermissionedDrive.Drive.Type.Value)
                        .ThenBy(d => d.PermissionedDrive.Permission)
                        .ToList()
                })
                .OrderBy(g => OdinSystemSerializer.Serialize(g), StringComparer.Ordinal)
                .ToList()
        };

        var ownedDrives = (await driveManager.GetDrivesByAppIdAsync(appId, appContext))
            .Where(d => CallingApp.Owns(d.AppId, appId))
            .Select(d => d.TargetDriveInfo)
            .OrderBy(d => d.Alias.Value)
            .ToList();

        var ownedCircles = (await circleDefinitionService.GetCirclesAsync())
            .Where(c => CallingApp.Owns(c.AppId, appId))
            .Select(c => c.Id.Value)
            .Order()
            .ToList();

        var content = OdinSystemSerializer.Serialize(new { permissions, ownedDrives, ownedCircles });
        return new AppGrants
        {
            AppId = appId,
            GrantsVersion = Convert.ToHexStringLower(SHA256.HashData(content.ToUtf8ByteArray()).AsSpan(0, 16)),
            PermissionContext = permissions,
            OwnedDrives = ownedDrives,
            OwnedCircles = ownedCircles
        };
    }
}

/// <summary>
/// An app's grants (<see cref="AppGrants"/>) may have changed: its registration, its drives' or circles' ownership.  Each
/// socket carrying the app reads them again, and is told when they did change.  Null <see cref="AppId"/>: any app's.
/// </summary>
public class AppGrantsMayHaveChangedNotification : MediatorNotificationBase
{
    public Guid? AppId { get; init; }
}
