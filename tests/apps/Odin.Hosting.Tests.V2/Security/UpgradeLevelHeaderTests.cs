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
    [TestCase(DataUpgradeLevel.Nudge)]
    [TestCase(DataUpgradeLevel.Required)]
    public async Task AnAppHearsTheUpgradesLevelWithItsVerifyToken(DataUpgradeLevel waiting)
    {
        var owner = await LoginAsOwner(Identities.Frodo); // set up: an identity that isn't never upgrades
        var app = await AppSession.SetupAsync(owner, new PermissionSetGrantRequest { Drives = [], PermissionSet = new PermissionSet() });
        var config = Host.GetTenantScope(owner.Identity.DomainName).Resolve<TenantConfigService>();

        var current = await app.Auth.VerifyToken();
        Assert.That(current.Headers.Contains(OdinHeaderNames.UpgradeLevel), Is.False, "up to date");

        // The newest version this level is the most a waiting step asks: one that waits only for optional steps sends
        // nothing (below)
        var versions = Enumerable.Range(0, Odin.Services.Version.DataVersionNumber)
            .Where(v => DataUpgradeLevels.Waiting(v) == waiting).ToList();
        Assume.That(versions, Is.Not.Empty, $"a version of the release waits for a {waiting} step");
        var stepBehind = versions.Last();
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

    /// <summary>An identity behind by optional steps alone counts as up to date: no client is told.</summary>
    [Test]
    public async Task AnAppHearsNothingWhileOnlyOptionalStepsWait()
    {
        var optionalOnly = Enumerable.Range(0, Odin.Services.Version.DataVersionNumber)
            .Where(v => DataUpgradeLevels.Waiting(v) == DataUpgradeLevel.Optional).ToList();
        Assume.That(optionalOnly, Is.Not.Empty, "the release's newest steps are optional");

        var owner = await LoginAsOwner(Identities.Frodo);
        var app = await AppSession.SetupAsync(owner, new PermissionSetGrantRequest { Drives = [], PermissionSet = new PermissionSet() });
        var config = Host.GetTenantScope(owner.Identity.DomainName).Resolve<TenantConfigService>();

        await config.ForceVersionNumberAsync(optionalOnly.First());
        try
        {
            var behind = await app.Auth.VerifyToken();
            Assert.That(behind.Headers.Contains(OdinHeaderNames.RequiresUpgrade), Is.False);
            Assert.That(behind.Headers.Contains(OdinHeaderNames.UpgradeLevel), Is.False);
        }
        finally
        {
            await config.ForceVersionNumberAsync(Odin.Services.Version.DataVersionNumber);
        }
    }

    /// <summary>
    /// A Nudge step blocks nothing: the owner's version info says pending until it has run, and up to date once it
    /// failed on this build, with no X-REQUIRES-UPGRADE for an app.
    /// </summary>
    [Test]
    public async Task ANudgeStepThatFailedOnThisBuild_StaysQuiet()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var app = await AppSession.SetupAsync(owner, new PermissionSetGrantRequest { Drives = [], PermissionSet = new PermissionSet() });
        var scope = Host.GetTenantScope(owner.Identity.DomainName);
        var config = scope.Resolve<TenantConfigService>();
        var scheduler = scope.Resolve<VersionUpgradeScheduler>();
        await ForceNudgeOnlyVersionAsync(owner);
        try
        {
            Assert.That(await scheduler.GetUpgradeStateAsync(), Is.EqualTo(UpgradeState.Pending), "before it has run");

            await config.SetVersionFailureInfoAsync((await config.GetVersionInfoAsync()).DataVersionNumber + 1);
            Assert.That(await scheduler.GetUpgradeStateAsync(), Is.EqualTo(UpgradeState.UpToDate), "failed on this build");
            Assert.That((await app.Auth.VerifyToken()).Headers.Contains(OdinHeaderNames.RequiresUpgrade), Is.False);
        }
        finally
        {
            await config.DeleteFailureInfo();
            await config.ForceVersionNumberAsync(Odin.Services.Version.DataVersionNumber);
        }
    }
}
