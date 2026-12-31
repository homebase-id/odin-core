#nullable enable
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Hosting;
using Odin.Services.Authentication.YouAuth;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Peer.AppNotification;

namespace Odin.Hosting.Tests.V2.Api;

/// <summary>
/// A member's device on the sharer's server with the token its own server fetched for the peer socket, as a daemon would
/// download what is shared with it.
/// </summary>
internal sealed class PeerTokenCaller : IV2Caller
{
    public OdinId Identity { get; }
    public InProcessApiClientFactory Factory { get; }
    public AuthV2Client Auth { get; }
    public DriveHandles Drives { get; }
    public V1Handles V1 { get; }

    private PeerTokenCaller(OdinHost host, OdinId sharer, ClientAuthenticationToken token, SensitiveByteArray? sharedSecret)
    {
        Identity = sharer;
        Factory = new InProcessApiClientFactory(host, YouAuthDefaults.XTokenCookieName, token, sharedSecret);
        Auth = new AuthV2Client(Identity, Factory);
        Drives = new DriveHandles(Identity, Factory);
        V1 = new V1Handles(Identity, Factory);
    }

    public static async Task<PeerTokenCaller> ForAsync(OwnerSession member, OwnerSession sharer)
    {
        var response = await member.RefitFor<IDrivePeerNotificationHttpClientApiV2>()
            .GetToken(new GetRemoteTokenRequest { Identity = sharer.Identity });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        var token = ClientAuthenticationToken.FromPortableBytes64(response.Content!.AuthenticationToken64);
        Assert.That(token.ClientTokenType, Is.EqualTo(ClientTokenType.PeerNotificationSubscriber));
        return new PeerTokenCaller(sharer.Host, sharer.Identity, token, response.Content.SharedSecret.ToSensitiveByteArray());
    }

    /// <summary>Any <paramref name="token"/> on the sharer's server, with no shared secret.</summary>
    public static PeerTokenCaller With(OwnerSession sharer, ClientAuthenticationToken token) =>
        new(sharer.Host, sharer.Identity, token, null);
}
