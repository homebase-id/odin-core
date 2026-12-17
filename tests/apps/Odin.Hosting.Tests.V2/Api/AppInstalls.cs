using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Services.Apps.Platform;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;

namespace Odin.Hosting.Tests.V2.Api;

#nullable enable

/// <summary>
/// What an app's install request sends of its own: the drives it owns and the circles it declares, here as the platform's
/// tree defines a pre-installed or known app, as the app ships them.
/// </summary>
public static class AppInstalls
{
    /// <summary>Every drive <paramref name="appId"/> owns, as its install sends them.</summary>
    public static List<CreateDriveRequest> OwnDrivesOf(Guid appId, byte[]? zkMasterKey = null) =>
        PlatformApps.AllDrives.Where(d => d.AppId == appId).Select(d => OwnDrive(d, zkMasterKey)).ToList();

    /// <summary>
    /// A drive as an install sends it: <paramref name="definition"/>'s settings, a private one with its keys made in the
    /// owner's browser from <paramref name="zkMasterKey"/>.
    /// </summary>
    public static CreateDriveRequest OwnDrive(CreateDriveRequest definition, byte[]? zkMasterKey = null) => new()
    {
        Name = definition.Name, TargetDrive = definition.TargetDrive, Metadata = definition.Metadata, AppId = definition.AppId,
        DriveSlug = definition.DriveSlug, DriveTypeSlug = definition.DriveTypeSlug,
        AllowAnonymousReads = definition.AllowAnonymousReads, AllowSubscriptions = definition.AllowSubscriptions,
        AllowCdn = definition.AllowCdn, RequirePayloadHashes = definition.RequirePayloadHashes,
        BlockEnumeration = definition.BlockEnumeration, OwnerOnly = definition.OwnerOnly, Attributes = definition.Attributes,
        SharingModel = definition.SharingModel,
        ZkKeys = definition.SharingModel.IsZeroKnowledgeDrive()
            ? ZkBrowser.MakeDriveKeys(definition.TargetDrive.Alias, zkMasterKey!).Request
            : null
    };

    /// <summary>The circles <paramref name="appId"/>'s install declares: as defined, its well-known ids included.</summary>
    public static List<CreateAppCircleRequest> CirclesOf(Guid appId) =>
        PlatformApps.AllCircles.Where(c => c.AppId == appId).Select(c => new CreateAppCircleRequest
        {
            Id = c.Id.Value, Name = c.Name, Slug = c.Slug, Description = c.Description, Emoji = c.Emoji, DriveGrants = c.DriveGrants,
            Permissions = c.Permissions, Designation = c.Designation, GrantOn = c.GrantOn
        }).ToList();
}
