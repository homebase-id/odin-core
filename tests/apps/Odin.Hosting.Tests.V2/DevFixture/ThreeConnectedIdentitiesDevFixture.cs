#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.OwnerApi.Authentication;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Hosting;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Refit;

namespace Odin.Hosting.Tests.V2.DevFixture;

/// <summary>
/// NOT A TEST: sets up anon, dominion and thirdparty.dotyou.cloud on the local dev server (:4444) for Filesync's
/// cross-identity tests: owner password, initialize, zero-knowledge owner keys and the built-in private drives (as a
/// first login does), and all three connected to each other. No Filesync install: Filesync's own registration does that.
/// Writes one file per identity to <c>ODIN_DEV_FIXTURE_DIR</c>/&lt;name&gt;-fixture.json, mode 600.
/// Refuses an identity that already has a password.
/// </summary>
[TestFixture]
[Explicit("A local tool for the dev server, not a test")]
public class ThreeConnectedIdentitiesDevFixture
{
    private const string Password = "a";
    private const int DevServerPort = 4444;
    private static readonly string[] Names = ["anon.dotyou.cloud", "dominion.dotyou.cloud", "thirdparty.dotyou.cloud"];
    private static readonly DevServer Dev = new(DevServerPort, Names.ToHashSet());

    [Test]
    public async Task SetUpThreeConnectedIdentities()
    {
        var dir = Environment.GetEnvironmentVariable("ODIN_DEV_FIXTURE_DIR");
        Assert.That(dir, Is.Not.Null.And.Not.Empty, "Set ODIN_DEV_FIXTURE_DIR to the folder the files go to");
        foreach (var name in Names)
        {
            Assert.That(await IsPasswordSetAsync(name), Is.False, $"{name} has a password: someone uses it, so this tool won't touch it");
            Assert.That(File.Exists(PathFor(dir!, name)), Is.False, $"{PathFor(dir!, name)} exists");
        }

        var owners = new List<OwnerSession>();
        foreach (var name in Names)
        {
            // Written before the password is set, so a run that fails part way still leaves a way in
            var result = new Dictionary<string, object> { ["identity"] = name, ["devServer"] = $"https://{name}", ["password"] = Password };
            await WriteAsync(dir!, name, result);

            var owner = await OwnerSession.LoginToDevServerAsync(Dev, name, Password, setPassword: true);
            await owner.Admin.InitializeIdentity();
            var (zkMasterKey, _, _) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(owner, Password);
            var drives = await ZkOwnerSteps.CreateMissingDrivesAsync(owner, zkMasterKey);

            result["zkMasterKey"] = Convert.ToBase64String(zkMasterKey);
            result["builtInPrivateDrivesCreated"] = drives.Keys.ToList();
            await WriteAsync(dir!, name, result);
            owners.Add(owner);
            TestContext.Out.WriteLine($"{name}: initialized, zero knowledge, {drives.Count} private drives");
        }

        for (var i = 0; i < owners.Count; i++)
        {
            for (var j = i + 1; j < owners.Count; j++)
            {
                await PeerFlow.ConnectAsync(owners[i], owners[j]);
                var review = await new V2ConnectionNetworkClient(owners[i].Identity, owners[i].Factory).MarkReviewedAsync(owners[j].Identity);
                Assert.That(review.IsSuccessStatusCode, Is.True, $"review: {review.StatusCode} {review.Error?.Content}");
                TestContext.Out.WriteLine($"{owners[i].Identity} <-> {owners[j].Identity}: connected");
            }
        }

        foreach (var name in Names)
        {
            var path = PathFor(dir!, name);
            var result = JsonSerializer.Deserialize<Dictionary<string, object>>(await File.ReadAllTextAsync(path))!;
            result["connectedTo"] = Names.Where(n => n != name).ToList();
            await WriteAsync(dir!, name, result);
        }
    }

    /// <summary>The connect part alone, for identities the set-up already initialized</summary>
    [Test]
    public async Task ConnectTheThree()
    {
        var dir = Environment.GetEnvironmentVariable("ODIN_DEV_FIXTURE_DIR")!;
        var owners = new List<OwnerSession>();
        foreach (var name in Names)
        {
            owners.Add(await OwnerSession.LoginToDevServerAsync(Dev, name, Password, setPassword: false));
        }

        for (var i = 0; i < owners.Count; i++)
        {
            for (var j = i + 1; j < owners.Count; j++)
            {
                await PeerFlow.ConnectAsync(owners[i], owners[j]);
                var review = await new V2ConnectionNetworkClient(owners[i].Identity, owners[i].Factory).MarkReviewedAsync(owners[j].Identity);
                Assert.That(review.IsSuccessStatusCode, Is.True, $"review: {review.StatusCode} {review.Error?.Content}");
                TestContext.Out.WriteLine($"{owners[i].Identity} <-> {owners[j].Identity}: connected");
            }
        }

        foreach (var name in Names)
        {
            var path = PathFor(dir, name);
            var result = JsonSerializer.Deserialize<Dictionary<string, object>>(await File.ReadAllTextAsync(path))!;
            result["connectedTo"] = Names.Where(n => n != name).ToList();
            await WriteAsync(dir, name, result);
        }
    }

    /// <summary>
    /// anon's Filesync editors circle (slug filesync-edit, Write on the Filesync drive), made as chat-kmp's editorsCircle()
    /// makes it, with dominion in it: the server takes an Edit share only to someone another circle already grants
    /// Write, and chat-kmp fills that circle only from Edit shares that exist.
    /// </summary>
    [Test]
    public async Task GiveDominionWriteOnAnonsFilesyncDrive()
    {
        var anon = await OwnerSession.LoginToDevServerAsync(Dev, Names[0], Password, setPassword: false);
        var circleId = Guid.NewGuid();
        var create = await anon.RefitFor<Odin.Hosting.Tests.OwnerApi.ApiClient.Membership.Circles.IRefitOwnerCircleDefinition>()
            .CreateCircleDefinition(new Odin.Services.Membership.Circles.CreateCircleRequest
            {
                Id = circleId,
                Name = "Filesync editors",
                Slug = new Odin.Core.OdinSlug("filesync-edit"),
                Description = "People who can change files you share with them through Homebase Filesync, and add files to your Filesync drive",
                AppId = FilesyncAppId,
                DriveGrants =
                [
                    new Odin.Services.Authorization.ExchangeGrants.DriveGrantRequest
                    {
                        PermissionedDrive = new Odin.Services.Authorization.ExchangeGrants.PermissionedDrive
                        {
                            Drive = FilesyncDrive, Permission = Odin.Services.Drives.DrivePermission.Write
                        }
                    }
                ]
            });
        Assert.That(create.IsSuccessStatusCode, Is.True, $"create: {create.StatusCode} {create.Error?.Content}");

        var add = await anon.Connections.GrantCircle(circleId, new Odin.Core.Identity.OdinId(Names[1]));
        Assert.That(add.IsSuccessStatusCode, Is.True, $"add dominion: {add.StatusCode} {add.Error?.Content}");
        TestContext.Out.WriteLine($"anon's filesync-edit circle {circleId}, dominion in it");
    }

    private static readonly Guid FilesyncAppId = Guid.Parse("03ae1a49cdae483f9da7fedc0e8f20b9");

    private static readonly Odin.Services.Drives.TargetDrive FilesyncDrive = new()
    {
        Alias = Guid.Parse("cfceb937-b868-496b-91cb-3402f18320f8"),
        Type = Guid.Parse("5da48122-e946-487a-8b9d-589642f3c91d")
    };

    private static string PathFor(string dir, string name) => Path.Combine(dir, $"{name.Split('.')[0]}-fixture.json");

    // Readable by its owner alone: it holds the password and keys
    private static async Task WriteAsync(string dir, string name, Dictionary<string, object> result)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using var file = new FileStream(PathFor(dir, name), options);
        await JsonSerializer.SerializeAsync(file, result, new JsonSerializerOptions { WriteIndented = true });
    }

    private static async Task<bool> IsPasswordSetAsync(string identity)
    {
        using var client = new HttpClient(Dev.CreateHandler()) { BaseAddress = Dev.BaseFor(identity) };
        var response = await RestService.For<IOwnerAuthenticationClient>(client).IsPasswordSet();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{identity}: is a password set?");
        return response.Content;
    }
}
