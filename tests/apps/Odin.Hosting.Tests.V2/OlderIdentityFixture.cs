#nullable enable
using System.Threading.Tasks;

namespace Odin.Hosting.Tests.V2;

/// <summary>
/// A fixture whose identities stand for older ones: the baseline of each has the Chat drive an older identity keeps
/// (<see cref="OlderIdentityDrives"/>).
/// </summary>
public abstract class OlderIdentityFixture : V2Fixture
{
    protected override async Task WarmTenantBaselineAsync()
    {
        await base.WarmTenantBaselineAsync();
        foreach (var identity in HostIdentities)
        {
            await GiveTheChatDriveAnOlderIdentityHasAsync(await LoginAsOwner(identity));
        }
    }
}
