using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Controllers.Base.Membership.Connections;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Membership.Circles;

namespace Odin.Hosting.Tests.V2.Api;

/// <summary>Arrange helpers for circles an app owns.</summary>
public static class AppCircles
{
    /// <summary>
    /// A stand-in for an app-locked circle share key, which the server can't open: format version 2, then
    /// <paramref name="fill"/>; 61 bytes unless a test needs another length.
    /// </summary>
    public static byte[] ShareKeyBlob(int length = 61, byte fill = 0)
    {
        var blob = Enumerable.Repeat(fill, length).ToArray();
        blob[0] = CircleShareKeyService.FormatVersion;
        return blob;
    }

    /// <summary>An app with no permission keys, its own drive, and a circle of its own granting Write on it.</summary>
    public static async Task<(AppSession App, Guid CircleId, TargetDrive Drive)> AppWithItsOwnCircleAsync(OwnerSession owner)
    {
        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "the app's", allowAnonymousReads: false);
        var app = await AppSession.SetupAsync(owner, drive, DrivePermission.All, [], knownAppId: appId);

        var circleId = Guid.NewGuid();
        await owner.Admin.CreateCircle(circleId, "the app's circle", new PermissionSetGrantRequest { Drives = [WriteOn(drive)] }, appId);
        return (app, circleId, drive);
    }

    /// <summary>The app adds <paramref name="identity"/> to its circle.</summary>
    public static async Task AddMemberAsync(AppSession app, Guid circleId, string identity)
    {
        var add = await app.RefitFor<IConnectionNetworkHttpClientApiV2>()
            .GrantCircle(new AddCircleMembershipRequest { CircleId = circleId, OdinId = identity });
        Assert.That(add.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"adding {identity} to circle {circleId}: {add.Error?.Content}");
    }

    public static DriveGrantRequest WriteOn(TargetDrive drive) => On(drive, DrivePermission.Write);

    public static DriveGrantRequest On(TargetDrive drive, DrivePermission permission) =>
        new() { PermissionedDrive = new PermissionedDrive { Drive = drive, Permission = permission } };
}
