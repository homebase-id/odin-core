using System.Threading.Tasks;
using Refit;

namespace Odin.Services.Peer.Keys;

/// <summary>Asks a connected identity for its public keys (<see cref="PeerKeysService"/>)</summary>
public interface IPeerKeysHttpClient
{
    [Post(PeerApiPathConstants.KeysV1)]
    Task<ApiResponse<PeerKeysAnswer>> GetKeys();
}
