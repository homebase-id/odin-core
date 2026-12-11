using System;
using System.Collections.Generic;
using Odin.Core;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using static Odin.Services.Apps.Platform.AppDefinition;

namespace Odin.Services.Apps.Platform;

/// <summary>Location: the identity's location, shared in an emergency.  A pre-installed app.</summary>
public static class LocationApp
{
    // The ids first: other apps' definitions read them while this one may still be being made
    public static readonly Guid AppId = Guid.Parse("177d78f6-4084-45f3-b6d1-1f4735936fac");

    // DO NOT CHANGE A DRIVE'S ALIAS OR TYPE: the drive exists on identities, and its alias is its storage id.
    public static readonly TargetDrive LocationDrive = new()
    {
        Alias = Guid.Parse("2e191a14-8640-4ebc-b0c8-aaac913f6fa8"),
        Type = Guid.Parse("9dbc3bf5-ca24-4d7d-98ca-6933af0ad491")
    };

    /// <summary>
    /// How far back an emergency contact reads, in seconds: the Location drive's own window for time-boxed reads
    /// (<see cref="TemporalRead.MaxAgeAttributeKey"/>).  The server's default today, but the drive's to state.
    /// </summary>
    private const long EmergencyReadWindowSeconds = 7 * 24 * 60 * 60;

    /// <summary>
    /// An emergency contact reads the Location drive only through the time-boxed read: inside the drive's window, and the
    /// owner is told.  Full Read would let them read every file at any time through a normal read, unnoticed.
    /// </summary>
    public static readonly CircleDefinition EmergencyLocationAccessCircle = new()
    {
        Id = Guid.Parse("8b5383a5927246f8a666f4f3fcb7392b"),
        Name = "Emergency Location Access",
        Slug = (OdinSlug)"emergency",
        Description = "Contains identities granted read access to your location in an emergency",
        Emoji = "🚨",
        AppId = AppId,
        GrantOn = CircleGrantOn.None,
        Designation = CircleDesignation.Personal,
        DriveGrants = [CircleGrant(LocationDrive, DrivePermission.ConditionalTemporalRead)],
        Permissions = new PermissionSet { Keys = [] }
    };

    public static readonly AppDefinition Definition = new(
        AppId, "Location", (OdinSlug)"location",
        Drives:
        [
            // SelectiveShare, so its files can be shared with the Emergency circle: the owner's browser makes it with its
            // keys at a password login (PlatformApps.BrowserMadeDrives), never the server; an older identity's Server
            // Share drive is converted by the owner's browser, at its app's request (ZkDriveConversionService.ConvertibleDrives)
            new CreateDriveRequest
            {
                Name = "Location Drive", TargetDrive = LocationDrive, Metadata = "",
                AppId = AppId, DriveSlug = (OdinSlug)"location", DriveTypeSlug = (OdinSlug)"location",
                AllowAnonymousReads = false, OwnerOnly = false, SharingModel = DriveSharingModel.SelectiveShare,
                Attributes = new Dictionary<string, string>
                    { { TemporalRead.MaxAgeAttributeKey, EmergencyReadWindowSeconds.ToString() } }
            }
        ],
        Circles: [EmergencyLocationAccessCircle],
        Grants: [Grant(LocationDrive, DrivePermission.ReadWrite)],
        // UseTransitRead, on its own token: a contact's Location app reads the owner's drive (time-boxed) and its copy of
        // the circle key; the owner's fetches each contact's Location drive public key to seal that key to
        Permissions: new PermissionSet(PermissionKeys.UseTransitRead))
    {
        RegisteredName = "Homebase - Location"
    };
}
