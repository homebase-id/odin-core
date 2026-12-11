#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Ported.Peer;
using Odin.Services.Peer.AppNotification;
using Odin.Services.Util;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Refit;

namespace Odin.Hosting.Tests.V2.Security;

/// <summary>
/// An app refused for a permission key its token lacks gets the error code <c>missingPermissionKey</c> and the keys any one
/// of which would have done (<c>permissionKeys</c>), so its client can tell that from the other identity refusing it,
/// which also answers 403.
/// </summary>
[TestFixture]
public class MissingPermissionKeyTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Pippin];

    [Test]
    public async Task APeerUpdateWithoutUseTransitWriteNamesIt()
    {
        var app = await AppWithAsync(PermissionKeys.UseTransitRead);
        var drive = TargetDrive.NewTargetDrive();
        var metadata = SampleMetadataData.Create(fileType: 100, acl: AccessControlList.Connected, allowDistribution: true);

        var refused = await V2PeerUpdateByGtidTests.UpdateAsync(app, (OdinId)Identities.Frodo, drive, Guid.NewGuid(),
            metadata, V2PeerUpdateByGtidTests.Instructions(drive, new UploadManifest { PayloadDescriptors = [] }));

        AssertMissing(refused, PermissionKeys.UseTransitWrite);
    }

    [Test]
    public async Task APeerNotificationTokenWithoutUseTransitReadNamesIt()
    {
        var app = await AppWithAsync(PermissionKeys.UseTransitWrite);

        var refused = await app.RefitFor<IDrivePeerNotificationHttpClientApiV2>()
            .GetToken(new GetRemoteTokenRequest { Identity = (OdinId)Identities.Frodo });

        AssertMissing(refused, PermissionKeys.UseTransitRead);
    }

    /// <summary>Naming a peer's drive by slug needs either transit key: both are named</summary>
    [Test]
    public async Task ResolvingAPeerDriveBySlugWithNeitherTransitKeyNamesBoth()
    {
        var app = await AppWithAsync(PermissionKeys.ReadConnections);

        var refused = await app.RefitFor<IPeerAppDriveHttpClientApiV2>()
            .GetFileHeaderByGtid(Identities.Frodo, "some-app", "some-drive", Guid.NewGuid());

        AssertMissing(refused, PermissionKeys.UseTransitWrite, PermissionKeys.UseTransitRead);
    }

    /// <summary>Fetching a peer drive's public key reads it, so either transit key does: both are named</summary>
    [Test]
    public async Task FetchingAPeerDrivePublicKeyWithNeitherTransitKeyNamesBoth()
    {
        var app = await AppWithAsync(PermissionKeys.ReadConnections);

        var refused = await app.RefitFor<IPeerAppDriveHttpClientApiV2>()
            .GetDriveWriteOnlyPublicKey(Identities.Frodo, "some-app", "some-drive");

        AssertMissing(refused, PermissionKeys.UseTransitWrite, PermissionKeys.UseTransitRead);
    }

    /// <summary>An app of Pippin's holding only <paramref name="key"/></summary>
    private async Task<AppSession> AppWithAsync(int key)
    {
        var pippin = await LoginAsOwner(Identities.Pippin);
        var drive = TargetDrive.NewTargetDrive();
        await pippin.Admin.CreateDrive(drive, "app drive");
        return await AppSession.SetupAsync(pippin, drive, DrivePermission.ReadWrite, [key]);
    }

    private static void AssertMissing(IApiResponse response, params int[] keys)
    {
        Assert.That((response.StatusCode, response.ErrorCode()),
            Is.EqualTo((HttpStatusCode.Forbidden, OdinClientErrorCode.MissingPermissionKey)), response.Error?.Content);
        var problem = OdinSystemSerializer.Deserialize<Microsoft.AspNetCore.Mvc.ProblemDetails>(response.Error!.Content!)!;
        var named = ((JsonElement)problem.Extensions["permissionKeys"]!).EnumerateArray().Select(k => k.GetInt32());
        Assert.That(named, Is.EqualTo(keys), response.Error.Content);
    }
}
