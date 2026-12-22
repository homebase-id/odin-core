using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Odin.Hosting.Authentication.Peer;
using Odin.Hosting.Controllers.Base;
using Odin.Services.Peer;
using Odin.Services.Peer.Keys;

namespace Odin.Hosting.Controllers.PeerIncoming;

/// <summary>
/// Another identity asks for this identity's public keys: its identity keys, and the write-only key of every drive the
/// caller may write to, by the caller's own grants (docs/contact-keys.md).  A connected identity's grants come from its
/// circles; any other caller is answered as the public is.
/// </summary>
[ApiController]
[Route(PeerApiPathConstants.KeysV1)]
[Authorize(Policy = PeerPerimeterPolicies.IsInOdinNetwork, AuthenticationSchemes = PeerAuthConstants.TransitCapiAuthScheme)]
[ApiExplorerSettings(GroupName = "peer-v1")]
public class PeerKeysController(PeerKeysService peerKeysService) : OdinControllerBase
{
    [HttpPost]
    public async Task<PeerKeysAnswer> GetKeys() => await peerKeysService.GetKeysForCallerAsync(WebOdinContext);
}
