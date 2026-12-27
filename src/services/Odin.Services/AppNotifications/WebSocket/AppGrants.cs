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

    /// <summary>A hash of the rest, stored nowhere: a client that sends it back gets the rest left out while it is the same</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GrantsVersion { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RedactedPermissionContext? PermissionContext { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<TargetDrive>? OwnedDrives { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Guid>? OwnedCircles { get; init; }

    /// <summary>The app is no longer authorized and is off the socket</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Removed { get; init; }

    /// <summary>These grants, or only the app and version when the client already has them (<paramref name="knownGrantsVersion"/>)</summary>
    public AppGrants AnswerTo(string? knownGrantsVersion) =>
        knownGrantsVersion == GrantsVersion ? new AppGrants { AppId = AppId, GrantsVersion = GrantsVersion } : this;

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
    /// <paramref name="appContext"/>'s grants, its circles found among <paramref name="circles"/>; each list in a fixed order so
    /// equal grants hash alike
    /// </summary>
    public static async Task<AppGrants> OfAsync(Guid appId, IOdinContext appContext, IDriveManager driveManager,
        IEnumerable<CircleDefinition> circles)
    {
        var redacted = appContext.PermissionsContext.Redacted(appContext.Caller.OdinClientContext);
        var permissions = new RedactedPermissionContext
        {
            PermissionGroups = redacted.PermissionGroups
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
                .ToList(),
            ZkAppKeyEncryptedSigningPrivateKey = redacted.ZkAppKeyEncryptedSigningPrivateKey
        };

        var (drives, circleIds) = await CallingApp.OwnedAsync(appId, driveManager, circles, appContext);
        var ownedDrives = drives.Select(d => d.TargetDriveInfo).OrderBy(d => d.Alias.Value).ToList();
        var ownedCircles = circleIds.Order().ToList();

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
