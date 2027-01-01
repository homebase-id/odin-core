#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Dns;
using Odin.Core.Serialization;
using Odin.Core.Util;
using Odin.Core.X509;
using Odin.Hosting.Authentication.YouAuth;
using Odin.Hosting.Controllers.OwnerToken.AppManagement;
using Odin.Hosting.Controllers.OwnerToken.Security;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.Tests.V2.Hosting;
using Odin.Hosting.Tests.V2.OwnerConsole;
using Odin.Hosting.Tests.V2.Ported.Shamir;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Hosting.UnifiedV2;
using Odin.Hosting.UnifiedV2.Authentication.Policy;
using Odin.Hosting.UnifiedV2.Security;
using Odin.Services.Apps.Platform;
using Odin.Services.Authentication.Owner;
using Odin.Services.Authentication.YouAuth;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Certificate;
using Odin.Services.Configuration;
using Odin.Services.Dns.Health;
using Odin.Services.Drives;
using Odin.Services.JobManagement;
using Odin.Services.Peer.AppNotification;
using Odin.Services.Registry.Registration;
using Odin.Services.Security;
using Odin.Services.Security.Health;
using Odin.Services.Security.Job;
using Odin.Services.Security.PasswordRecovery.Shamir;
using Odin.Services.Security.PasswordRecovery.Shamir.ShardRequestApproval;
using Odin.Services.Security.ZeroKnowledge;
using Refit;

namespace Odin.Hosting.Tests.V2.Security;

/// <summary>
/// The security routes the Chat app may call beside the owner console (<see cref="V2SecurityStatusController"/>): what it
/// reads and changes there, that nobody else gets in, and that nothing else opened up with them.
/// </summary>
[TestFixture]
public class V2SecurityStatusRoutesTests : ShamirFixture
{
    public interface IRoutes
    {
        [Get(UnifiedApiRouteConstants.SecurityRecovery + "/shard-request-list")]
        Task<ApiResponse<List<ShardApprovalRequest>>> GetShardRequestList();

        [Post(UnifiedApiRouteConstants.SecurityRecovery + "/reject-shard-request")]
        Task<ApiResponse<HttpContent>> RejectShardRequest([Body] RejectShardRequest request);

        [Get(UnifiedApiRouteConstants.Security + "/account-status")]
        Task<ApiResponse<AccountStatusResponse>> GetAccountStatus();

        [Post(UnifiedApiRouteConstants.Security + "/delete-account")]
        Task<ApiResponse<HttpContent>> DeleteAccount([Body] DeleteAccountRequest request);

        [Post(UnifiedApiRouteConstants.Security + "/undelete-account")]
        Task<ApiResponse<HttpContent>> UndeleteAccount([Body] DeleteAccountRequest request);

        [Get(UnifiedApiRouteConstants.Dns + "/status")]
        Task<ApiResponse<DnsHealthResult>> GetDnsStatus();
    }

    /// <summary>The host's automated identities too, for an automated deal.</summary>
    protected override string[] HostIdentities => [Identities.Frodo, .. PlayerIdentities.Union(AutomatedPlayerIdentities)];

    private static readonly Type[] StatusController = [typeof(V2SecurityStatusController)];

    /// <summary>No test here asks real DNS: every domain has its records, in a zone of its own that isn't signed.</summary>
    protected override void ConfigureRootContainer(ContainerBuilder cb)
    {
        base.ConfigureRootContainer(cb);

        var records = new Mock<IDnsLookupService>();
        records.Setup(x => x.GetAuthoritativeDomainDnsStatusAsync(It.IsAny<AsciiDomainName>(),
                It.IsAny<IReadOnlyCollection<DnsConfig>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, new List<DnsConfig> { new() { Type = "A", Name = "", Status = DnsLookupRecordStatus.Success } }));
        cb.RegisterInstance(records.Object).As<IDnsLookupService>().SingleInstance();

        var authority = new Mock<IAuthoritativeDnsLookup>();
        authority.Setup(x => x.LookupDomainAuthorityAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IAuthoritativeDnsLookupResult>());
        authority.Setup(x => x.LookupZoneApexAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string domain, CancellationToken _) => domain);
        cb.RegisterInstance(authority.Object).As<IAuthoritativeDnsLookup>().SingleInstance();

        cb.RegisterInstance(Mock.Of<IDnssecLookup>()).As<IDnssecLookup>().SingleInstance();
    }

    /// <summary>
    /// The Chat app as provisioning registers it, with only what its definition grants: once the owner's browser has made
    /// Chat's drive.
    /// </summary>
    private async Task<AppSession> ChatOf(OwnerSession owner)
    {
        await MakeZeroKnowledgeAsync(owner);
        await ZkOwnerSteps.CreateMissingDrivesAsync(owner, ZkMasterKeyOf(owner));
        return await AppSession.ForRegisteredAppAsync(owner, ChatApp.AppId);
    }

    private static string Recovery(string route) => $"{UnifiedApiRouteConstants.SecurityRecovery}/{route}";

    private static async Task<string> PlainGetAsync(IV2Caller caller, string path)
    {
        using var client = caller.Factory.CreatePlainHttpClient(caller.Identity);
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"{path}: {body}");
        return body;
    }

    private static async Task<T> OkAsync<T>(Task<ApiResponse<T>> call)
    {
        var response = await call;
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        return response.Content!;
    }

    private static async Task<RecoveryInfo> RecoveryInfoOnV2Async(IV2Caller caller, bool live = false) =>
        OdinSystemSerializer.DeserializeOrThrow<RecoveryInfo>(
            await PlainGetAsync(caller, Recovery($"recovery-info?live={(live ? "true" : "false")}")));

    //
    // Who gets in
    //

    [Test]
    public void TheOpenedRoutesAreTheAgreedOnes()
    {
        Assert.That(typeof(V2SecurityStatusController).GetCustomAttribute<UnifiedV2AuthorizeAttribute>()?.Policy,
            Is.EqualTo(UnifiedPolicies.OwnerOrChatApp));
        Assert.That(V2OwnerSecurityRoutesTests.RoutesOf(typeof(V2SecurityStatusController)).Select(r => $"{r.Method} {r.Path}"),
            Is.EquivalentTo(new[]
            {
                "GET /api/v2/security/recovery/recovery-info",
                "GET /api/v2/security/recovery/monthly-security-health-report-status",
                "POST /api/v2/security/recovery/update-monthly-security-health-report-status",
                "GET /api/v2/security/recovery/shard-request-list",
                "POST /api/v2/security/recovery/reject-shard-request",
                "GET /api/v2/security/account-status",
                "GET /api/v2/dns/status"
            }));
    }

    [Test]
    public async Task AnotherAppIsRefused_WhateverItHolds()
    {
        var (owner, _) = Cast();
        var allKeys = await SetupCaller(CallerSpec.SampleAppWithAllKeys());
        var withTheDrive = await AppSession.SetupAsync(owner, RecoveryApp.ShardRecoveryDrive, DrivePermission.ReadWrite);
        var contacts = await AppSession.ForRegisteredAppAsync(owner, ContactsApp.AppId);

        foreach (var (app, who) in new[] { (allKeys, "all keys"), (withTheDrive, "the recovery drive"), (contacts, "Contacts") })
        {
            using var client = app.Factory.CreatePlainHttpClient(owner.Identity);
            await V2OwnerSecurityRoutesTests.AssertRefusedOnAsync(StatusController, client, $"an app with {who}");
        }
    }

    [Test]
    public async Task AGuestAPeerAndNoLoginAreRefused()
    {
        var (owner, players) = Cast();
        var guest = await SetupCaller(CallerSpec.Guest(DriveSpec.Anon(), DrivePermission.Read));
        using (var client = guest.Factory.CreatePlainHttpClient(owner.Identity))
        {
            await V2OwnerSecurityRoutesTests.AssertRefusedOnAsync(StatusController, client, "a guest");
        }

        var sam = players[0];
        await PrepareConnectionsAsync(owner, [sam]);
        var peer = await PeerTokenCaller.ForAsync(sam, owner);
        using (var client = peer.Factory.CreatePlainHttpClient(owner.Identity))
        {
            await V2OwnerSecurityRoutesTests.AssertRefusedOnAsync(StatusController, client, "a connected peer");
        }

        using var anonymous = Host.CreateAnonymousClient(owner.Identity);
        await V2OwnerSecurityRoutesTests.AssertRefusedOnAsync(StatusController, anonymous, "no login");
    }

    /// <summary>A client tells by the 401 that its login ended.</summary>
    [Test]
    public async Task AnEndedLoginGetsA401()
    {
        var (owner, _) = Cast();
        var chat = await ChatOf(owner);
        await OkAsync(owner.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>()
            .DeleteAppClient(new GetAppClientRequest { AccessRegistrationId = chat.Token.Id }));
        var endedOwner = new InProcessApiClientFactory(Host, OwnerAuthConstants.CookieName, new ClientAuthenticationToken
        {
            Id = Guid.NewGuid(), AccessTokenHalfKey = owner.Token.AccessTokenHalfKey, ClientTokenType = ClientTokenType.Owner
        });

        foreach (var (factory, who) in new[] { (chat.Factory, "Chat"), (endedOwner, "the console") })
        {
            using var client = factory.CreatePlainHttpClient(owner.Identity);
            foreach (var (method, path) in V2OwnerSecurityRoutesTests.RoutesOf(typeof(V2SecurityStatusController)))
            {
                var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method.ToString()), path));
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), $"{who}, {method} {path}");
            }
        }
    }

    [Test]
    public async Task ChatIsStillRefusedOnEveryOwnerRoute()
    {
        var (owner, _) = Cast();
        var chat = await ChatOf(owner);
        using var client = chat.Factory.CreatePlainHttpClient(owner.Identity);
        await V2OwnerSecurityRoutesTests.AssertEveryOwnerRouteRefusesAsync(client, "the Chat app");
    }

    //
    // The monthly report
    //

    [Test]
    public async Task ChatSwitchesTheMonthlyReport_AndNoOtherFlag()
    {
        var (owner, _) = Cast();
        var chat = await ChatOf(owner);
        using var client = chat.Factory.CreatePlainHttpClient(owner.Identity);
        var config = Host.GetTenantScope(owner.Identity.DomainName).Resolve<TenantConfigService>();

        // One other flag away from its default, so a write that dropped the rest would show
        await OkAsync(owner.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>().UpdateFlag(new UpdateFlagRequest
        {
            FlagName = nameof(TenantConfigFlagNames.AnonymousVisitorsCanViewConnections), Value = "true"
        }));
        var before = JsonSerializer.SerializeToNode(await config.GetTenantSettingsAsync())!.AsObject();

        foreach (var enabled in new[] { true, false, true })
        {
            var expected = enabled ? "true" : "false";
            var changed = await client.PostAsync(Recovery($"update-monthly-security-health-report-status?enabled={expected}"), null);
            Assert.That(changed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await changed.Content.ReadAsStringAsync());

            Assert.That(await PlainGetAsync(chat, Recovery("monthly-security-health-report-status")), Is.EqualTo(expected));
            Assert.That(await PlainGetAsync(owner, Recovery("monthly-security-health-report-status")), Is.EqualTo(expected), "the console sees it");
        }

        var after = JsonSerializer.SerializeToNode(await config.GetTenantSettingsAsync())!.AsObject();
        before[nameof(TenantSettings.SendMonthlySecurityHealthReport)] = true;
        Assert.That(after.ToJsonString(), Is.EqualTo(before.ToJsonString()), "only the report's switch changed");

        foreach (var flag in Enum.GetNames<TenantConfigFlagNames>())
        {
            var refused = await chat.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>().UpdateFlag(new UpdateFlagRequest { FlagName = flag, Value = "true" });
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), flag);
        }

        Assert.That(JsonSerializer.Serialize(await config.GetTenantSettingsAsync()), Is.EqualTo(after.ToJsonString()));
    }

    //
    // Account and DNS
    //

    [Test]
    public async Task ChatReadsTheScheduledDeletionDate()
    {
        var (owner, _) = Cast();
        var chat = (await ChatOf(owner)).RefitFor<IRoutes>();
        var console = owner.RefitFor<IRoutes>();
        Assert.That((await OkAsync(chat.GetAccountStatus())).PlannedDeletionDate, Is.Null);

        async Task<DeleteAccountRequest> WithPasswordAsync() => new()
        {
            CurrentAuthenticationPasswordReply = await OwnerPasswordFlow.CalculateAuthenticationPasswordReplyAsync(Host,
                owner.Identity.DomainName, OwnerLogin.DefaultPassword)
        };

        await OkAsync(console.DeleteAccount(await WithPasswordAsync()));
        try
        {
            var asChat = await OkAsync(chat.GetAccountStatus());
            var asOwner = await OkAsync(console.GetAccountStatus());
            Assert.That(asChat.PlannedDeletionDate, Is.Not.Null);
            Assert.That((asChat.PlannedDeletionDate, asChat.PlanId), Is.EqualTo((asOwner.PlannedDeletionDate, asOwner.PlanId)));
        }
        finally
        {
            await OkAsync(console.UndeleteAccount(await WithPasswordAsync()));
        }
    }

    [Test]
    public async Task ChatReadsTheDnsStatusTheConsoleReads()
    {
        var (owner, _) = Cast();
        var asChat = await OkAsync((await ChatOf(owner)).RefitFor<IRoutes>().GetDnsStatus());
        var asOwner = await OkAsync(owner.RefitFor<IRoutes>().GetDnsStatus());

        Assert.That(asChat.Records, Has.Count.EqualTo(1));
        Assert.That(asChat.RecordsAreValid, Is.True);
        Assert.That(asChat.Dnssec.Status, Is.EqualTo(DnsHealthDnssecStatus.ZoneUnsigned));
        Assert.That(JsonSerializer.Serialize(asChat), Is.EqualTo(JsonSerializer.Serialize(asOwner)));
    }

    //
    // Recovery
    //

    [Test]
    public async Task ChatReadsTheRecoveryInfoTheConsoleReads_WithoutARecoverySetup()
    {
        var (owner, _) = Cast();
        var asChat = await PlainGetAsync(await ChatOf(owner), Recovery("recovery-info"));
        Assert.That(asChat, Is.EqualTo(await PlainGetAsync(owner, Recovery("recovery-info"))));

        using var json = JsonDocument.Parse(asChat);
        Assert.That(json.RootElement.GetProperty("isConfigured").GetBoolean(), Is.False);
        Assert.That(json.RootElement.GetProperty("dealNeedsDealing").GetBoolean(), Is.False);
    }

    [Test]
    public async Task ChatReadsAFriendDeal_AndLiveAsksTheFriends()
    {
        var (owner, players, config) = await ArrangeDelegateShardsAsync();
        var chat = await ChatOf(owner);

        Assert.That((await RecoveryInfoOnV2Async(chat)).RecoveryRisk.HealthLastChecked, Is.Null,
            "without live, only what a check stored, and none has run");

        var live = await RecoveryInfoOnV2Async(chat, live: true);
        Assert.That(live.IsConfigured, Is.True);
        Assert.That(live.DealNeedsDealing, Is.False);
        Assert.That(live.RecoveryRisk.IsRecoverable, Is.True);
        Assert.That(live.RecoveryRisk.Players.Select(p => p.Player.OdinId), Is.EquivalentTo(players.Select(p => p.Identity)));
        Assert.That(live.RecoveryRisk.Players.Select(p => p.IsValid && p.IsConnected), Is.All.True);

        var asChat = await PlainGetAsync(chat, Recovery("recovery-info"));
        Assert.That(asChat, Is.EqualTo(await PlainGetAsync(owner, Recovery("recovery-info"))), "the console reads the result Chat's check stored");
        Assert.That(asChat, Is.EqualTo(await PlainGetAsync(owner,
            $"{OwnerApiPathConstants.SecurityRecoveryV1}/recovery-info")), "and so does V1's");

        AssertHoldsNoSecret(asChat);
        Assert.That(config.Envelopes, Is.Not.Empty);
        await AssertChatHasNoRecoveryDriveAsync(owner, chat);
    }

    /// <summary>The routes open by who calls, so an owner who took every permission from Chat changes nothing here.</summary>
    [Test]
    public async Task ChatWithoutAnyPermissionStillAsksTheFriends()
    {
        var (owner, _, _) = await ArrangeDelegateShardsAsync();
        var chat = await ChatOf(owner);
        await OkAsync(owner.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>().UpdateAppPermissions(
            new UpdateAppPermissionsRequest { AppId = ChatApp.AppId, PermissionSet = new PermissionSet(), Drives = [] }));

        var info = await RecoveryInfoOnV2Async(chat, live: true);
        Assert.That(info.RecoveryRisk.IsRecoverable, Is.True);
        Assert.That(info.RecoveryRisk.Players.Select(p => p.IsValid && p.IsConnected), Is.All.True);
    }

    /// <summary>
    /// The console's request removes such a deal before the page reads it; Chat's doesn't, and the friends still answer
    /// that their shards are fine.
    /// </summary>
    [Test]
    public async Task ChatSeesNoRecoverySetup_WhenTheFriendDealCanRecoverNothing()
    {
        var (owner, _, _) = await ArrangeDelegateShardsAsync();
        var chat = await ChatOf(owner);
        Assert.That((await RecoveryInfoOnV2Async(chat, live: true)).RecoveryRisk.IsRecoverable, Is.True);

        // As a reset with today's master key does
        await Host.GetTenantScope(owner.Identity.DomainName).Resolve<ZeroKnowledgeKeyService>().DeleteAsync();

        foreach (var live in new[] { false, true })
        {
            Assert.That((await RecoveryInfoOnV2Async(chat, live)).IsConfigured, Is.False, $"live={live}");
        }

        Assert.That((await RecoveryInfoOnV2Async(owner)).IsConfigured, Is.False, "the console says the same");
    }

    [Test]
    public async Task DealNeedsDealingIsTheConsolesOwnFlag()
    {
        var (owner, _) = Cast();
        var chat = await ChatOf(owner);
        await ArrangeServerMadeAutomatedDealAsync(owner);

        async Task AssertFlagAsync(bool expected)
        {
            Assert.That((await ZkOwnerSteps.GetStatusAsync(owner)).DealNeedsDealing, Is.EqualTo(expected), "security/zk");
            Assert.That((await RecoveryInfoOnV2Async(owner)).DealNeedsDealing, Is.EqualTo(expected), "the console");
            Assert.That((await RecoveryInfoOnV2Async(chat)).DealNeedsDealing, Is.EqualTo(expected), "the Chat app");
            Assert.That((await InfoAsTheHealthCheckJobAsync(owner)).DealNeedsDealing, Is.EqualTo(expected), "the monthly job");
        }

        await AssertFlagAsync(true);
        await DealAutomatedRecoveryAsync(owner);
        await AssertFlagAsync(false);
    }

    [Test]
    public async Task TheMonthlyHealthCheckJobStillRuns()
    {
        var (owner, _, _) = await ArrangeDelegateShardsAsync();
        Assert.That((await RecoveryInfoOnV2Async(owner)).RecoveryRisk.HealthLastChecked, Is.Null);

        var root = Host.Server.Services;
        using var certificate = X509Extensions.CreateSelfSignedEcDsaCertificate(owner.Identity.DomainName);
        var certificates = new Mock<ICertificateStore>();
        certificates.Setup(x => x.GetCertificateAsync(It.IsAny<string>())).ReturnsAsync(certificate);
        var job = ActivatorUtilities.CreateInstance<SecurityHealthCheckJob>(root, certificates.Object);
        job.Data = new SecurityHealthCheckJobData { Tenant = owner.Identity };

        var result = await job.Run(CancellationToken.None);

        Assert.That(result.Result, Is.EqualTo(RunResult.Repeat));
        var after = await RecoveryInfoOnV2Async(owner);
        Assert.That(after.RecoveryRisk.HealthLastChecked, Is.Not.Null, "it stored what the friends' servers answered");
        Assert.That(after.RecoveryRisk.IsRecoverable, Is.True);
    }

    /// <summary>What the job reads, with the context it makes itself: no master key, no app.</summary>
    private async Task<RecoveryInfo> InfoAsTheHealthCheckJobAsync(OwnerSession owner)
    {
        var scope = Host.GetTenantScope(owner.Identity.DomainName);
        var context = (IOdinContext)typeof(SecurityHealthCheckJob)
            .GetMethod("BuildOdinContext", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(new SecurityHealthCheckJob(null!, null!, null!), [owner.Identity])!;
        return await scope.Resolve<OwnerSecurityHealthService>().GetRecoveryInfo(live: false, context);
    }

    //
    // Helping a friend recover
    //

    [Test]
    public async Task ChatListsAndRejectsAFriendsRequest_AndItIsGoneFromTheConsoleToo()
    {
        var (dealer, players, config) = await ArrangeDelegateShardsAsync();
        var player = players[0];
        var chat = await ChatOf(player);
        var routes = chat.RefitFor<IRoutes>();
        Assert.That(await OkAsync(routes.GetShardRequestList()), Is.Empty);

        await EnterRecoveryModeAsync(dealer);

        var asOwner = await GetPlayerShardRequestAsync(config, player);
        var asChat = (await OkAsync(routes.GetShardRequestList())).Single();
        Assert.That((asChat.ShardId, asChat.Dealer, asChat.Created.milliseconds),
            Is.EqualTo((asOwner!.ShardId, dealer.Identity, asOwner.Created.milliseconds)));
        using (var key = JsonDocument.Parse(asChat.RecoveryPublicKeyJwk))
        {
            Assert.That(key.RootElement.TryGetProperty("d", out _), Is.False, "the friend's browser's public key, not its private one");
        }

        AssertHoldsNoSecret(JsonSerializer.Serialize(asChat));

        var wrongDealer = await routes.RejectShardRequest(new RejectShardRequest { ShardId = asChat.ShardId, OdinId = players[1].Identity });
        Assert.That(wrongDealer.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await OkAsync(routes.GetShardRequestList()), Has.Count.EqualTo(1));

        await OkAsync(routes.RejectShardRequest(new RejectShardRequest { ShardId = asChat.ShardId, OdinId = asChat.Dealer }));

        Assert.That(await OkAsync(routes.GetShardRequestList()), Is.Empty);
        Assert.That(await OkAsync(player.RefitFor<IRoutes>().GetShardRequestList()), Is.Empty, "the console, V2");
        Assert.That(await GetPlayerShardRequestAsync(config, player), Is.Null, "the console, V1");
        await AssertChatHasNoRecoveryDriveAsync(player, chat);

        // The shard itself is still kept for the friend, and the console rejects as before
        await DrainAndVerifyShardsAsync(dealer, players.Count);
        var other = (await OkAsync(players[1].RefitFor<IRoutes>().GetShardRequestList())).Single();
        await OkAsync(players[1].RefitFor<IRoutes>().RejectShardRequest(new RejectShardRequest { ShardId = other.ShardId, OdinId = other.Dealer }));
        Assert.That(await OkAsync(players[1].RefitFor<IRoutes>().GetShardRequestList()), Is.Empty);
    }

    private static void AssertHoldsNoSecret(string json)
    {
        foreach (var name in new[] { "encryptedShard", "encryptedMasterKey", "privateKey", "secret", "phrase", "envelope", "sharedKey" })
        {
            Assert.That(json, Does.Not.Contain(name).IgnoreCase);
        }
    }

    private static async Task AssertChatHasNoRecoveryDriveAsync(OwnerSession owner, AppSession chat)
    {
        var context = await chat.Auth.GetSecurityContext();
        Assert.That(context.StatusCode, Is.EqualTo(HttpStatusCode.OK), context.Error?.Content);
        Assert.That(context.Content!.PermissionContext.PermissionGroups.SelectMany(g => g.DriveGrants).Select(g => g.PermissionedDrive.Drive),
            Has.None.EqualTo(RecoveryApp.ShardRecoveryDrive));

        var read = await chat.Drives.Reader.GetBatchAsync(RecoveryApp.ShardRecoveryDrive.Alias, ZkTestFiles.QueryFor(Guid.NewGuid()));
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }
}
