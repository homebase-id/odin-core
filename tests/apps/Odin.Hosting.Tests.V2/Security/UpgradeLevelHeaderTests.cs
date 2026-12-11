using System.Linq;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Configuration.VersionUpgrade;

namespace Odin.Hosting.Tests.V2.Security;

/// <summary>Set apart: the identity's data version is put back a step, which every request to it sees.</summary>
[TestFixture]
[NonParallelizable]
public class UpgradeLevelHeaderTests : V2Fixture
{
    /// <summary>
    /// An app learns of an upgrade from verify-token's headers, not the owner's version info: the level goes with it, so
    /// a client can tell a nudge from a required upgrade.
    /// </summary>
    [Test]
    public async Task AnAppHearsTheUpgradesLevelWithItsVerifyToken()
    {
        var owner = await LoginAsOwner(Identities.Frodo); // set up: an identity that isn't never upgrades
        var app = await AppSession.SetupAsync(owner, new PermissionSetGrantRequest { Drives = [], PermissionSet = new PermissionSet() });
        var config = Host.GetTenantScope(owner.Identity.DomainName).Resolve<TenantConfigService>();

        var current = await app.Auth.VerifyToken();
        Assert.That(current.Headers.Contains(OdinHeaderNames.UpgradeLevel), Is.False, "up to date");

        var stepBehind = Odin.Services.Version.DataVersionNumber - 1;
        Assume.That(DataUpgradeLevels.MustRun(stepBehind), "the release's newest step must run for the headers to be sent");
        await config.ForceVersionNumberAsync(stepBehind);
        try
        {
            var behind = await app.Auth.VerifyToken();
            Assert.That(behind.Headers.TryGetValues(OdinHeaderNames.RequiresUpgrade, out var requires) ? requires.Single() : null,
                Is.EqualTo(bool.TrueString));
            Assert.That(behind.Headers.TryGetValues(OdinHeaderNames.UpgradeLevel, out var level) ? level.Single() : null,
                Is.EqualTo(DataUpgradeLevels.Waiting(stepBehind).ToString().ToLowerInvariant()));
        }
        finally
        {
            await config.ForceVersionNumberAsync(Odin.Services.Version.DataVersionNumber);
        }
    }
}
