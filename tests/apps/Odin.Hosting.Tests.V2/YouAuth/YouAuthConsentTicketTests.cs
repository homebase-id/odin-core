#nullable enable
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Services.Base;
using static Odin.Hosting.Tests.V2.YouAuth.YouAuthFlow;

namespace Odin.Hosting.Tests.V2.YouAuth;

/// <summary>
/// The owner's click on the consent page lets through the sign-in it was given to, once, and no other sign-in of the same
/// client: one with its own key pair (and so its own redirect and token) goes to the consent page as if none was given.
/// </summary>
[TestFixture]
public class YouAuthConsentTicketTests : V2Fixture
{
    private const string Domain = "amazoom.org";
    private const string DomainCallback = $"https://{Domain}/callback";

    [Test]
    public async Task AnAppsConsentLetsThroughOnlyTheSignInItWasGivenTo()
    {
        var owner = await LoginAsOwner();
        var appId = await owner.Admin.RegisterBareApp();
        var consented = ZkAppSteps.SignInRequest(appId, NewKeyPair(), wantsZkAppKey: false);
        var other = ZkAppSteps.SignInRequest(appId, NewKeyPair(), wantsZkAppKey: false);
        other.RedirectUri = "https://elsewhere.example/callback";

        await GiveConsentAsync(Host, owner, AssertRedirectsToConsent(await AuthorizeAsync(Host, owner, consented)));

        AssertRedirectsToConsent(await AuthorizeAsync(Host, owner, other));
        AssertRedirectsTo(await AuthorizeAsync(Host, owner, consented), consented.RedirectUri);
        AssertRedirectsToConsent(await AuthorizeAsync(Host, owner, consented));
    }

    [Test]
    public async Task ADomainsConsentForThisTimeLetsThroughOnlyTheSignInItWasGivenTo()
    {
        var owner = await LoginAsOwner();
        var askEveryTime = new ConsentRequirements { ConsentRequirementType = ConsentRequirementType.Always };
        var consented = DomainRequest(Domain, DomainCallback);
        var other = DomainRequest(Domain, DomainCallback);

        await GiveConsentAsync(Host, owner, AssertRedirectsToConsent(await AuthorizeAsync(Host, owner, consented)),
            consentRequirements: askEveryTime);

        AssertRedirectsToConsent(await AuthorizeAsync(Host, owner, other));
        AssertRedirectsTo(await AuthorizeAsync(Host, owner, consented), DomainCallback);
    }
}
