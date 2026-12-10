#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Controllers.OwnerToken.AppManagement;
using Odin.Hosting.Controllers.OwnerToken.YouAuth;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Apps;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Hosting.Tests.YouAuthApi;
using Odin.Services.Authentication.YouAuth;
using Odin.Services.Drives;
using static Odin.Hosting.Tests.V2.YouAuth.YouAuthFlow;

namespace Odin.Hosting.Tests.V2.YouAuth;

/// <summary>
/// One sign-in for several apps (<c>also_apps</c>, #2304): one consent page, one token exchange, and an ordinary client of
/// each app with its own token and zero-knowledge key; an app that can't sign in gets the reason, and the rest go on.
/// </summary>
[TestFixture]
public class YouAuthAlsoAppsTests : V2Fixture
{
    private const string Domain = "amazoom.org";
    private const string DomainCallback = $"https://{Domain}/callback";

    [Test]
    public async Task OneConsentGivesEachAppItsOwnTokenAndKey()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var (chat, chatDrive) = await AppWithItsOwnDriveAsync(frodo);
        var (filesync, filesyncDrive) = await AppWithItsOwnDriveAsync(frodo);
        var (location, locationDrive) = await AppWithItsOwnDriveAsync(frodo);

        var keyPair = NewKeyPair();
        var request = ZkAppSteps.SignInRequest(chat.AppId, keyPair);
        request.AlsoApps = $"{filesync.AppId},{location.AppId}";
        var returnUrl = AssertRedirectsToConsent(await AuthorizeAsync(Host, frodo, request));
        Assert.That(returnUrl.AlsoAppClientIds, Is.EqualTo(new[] { filesync.AppId.ToString(), location.AppId.ToString() }),
            "the consent page sees every app asked for");

        var (chatKey, chatLocked) = await ZkAppSteps.BackfillAsync(frodo, chat.AppId, zkMasterKey);
        var (filesyncKey, filesyncLocked) = await ZkAppSteps.BackfillAsync(frodo, filesync.AppId, zkMasterKey);
        var (locationKey, locationLocked) = await ZkAppSteps.BackfillAsync(frodo, location.AppId, zkMasterKey);
        await GiveConsentAsync(Host, frodo, returnUrl, ZkAppSteps.SealToSignIn(chatKey, keyPair), chatLocked,
            alsoAppsZkAppKeys: new Dictionary<string, AlsoAppZkAppKey>
            {
                [filesync.AppId.ToString()] = new() { Sealed = ZkAppSteps.SealToSignIn(filesyncKey, keyPair), Locked = filesyncLocked },
                [location.AppId.ToString()] = new() { Sealed = ZkAppSteps.SealToSignIn(locationKey, keyPair), Locked = locationLocked },
            });

        var (token, exchangeSecret) = await CompleteAsync(frodo, keyPair, request);

        Assert.That(ZkBrowser.Unseal(token.ZkAppKey!, ZkAppSteps.Pkcs8(keyPair)), Is.EqualTo(chatKey), "the primary app as before");
        Assert.That(token.Apps!.Select(a => (a.ClientId, a.Error)),
            Is.EqualTo(new[] { (filesync.AppId.ToString(), (string?)null), (location.AppId.ToString(), (string?)null) }),
            "an entry per app, in the order asked");

        var devices = new List<AppSession>();
        foreach (var (entry, appId, appKey) in new[] { (token.Apps[0], filesync.AppId, filesyncKey), (token.Apps[1], location.AppId, locationKey) })
        {
            Assert.That(ZkBrowser.Unseal(entry.ZkAppKey!, ZkAppSteps.Pkcs8(keyPair)), Is.EqualTo(appKey), $"{appId}'s own key");
            var (authToken, sharedSecret) = OpenAppToken(entry, exchangeSecret);
            devices.Add(AppSession.FromToken(frodo, appId, authToken, sharedSecret));
        }

        var (chatAuth, chatSecret) = OpenAppToken(token, exchangeSecret);
        var chatDevice = AppSession.FromToken(frodo, chat.AppId, chatAuth, chatSecret);
        var appDrives = new[] { chatDrive, filesyncDrive, locationDrive };
        Assert.That(appDrives.Intersect(await DrivesOfAsync(chatDevice)), Is.EqualTo(new[] { chatDrive }));
        Assert.That(appDrives.Intersect(await DrivesOfAsync(devices[0])), Is.EqualTo(new[] { filesyncDrive }),
            "Filesync's token is a client of Filesync, with its grants only");
        Assert.That(appDrives.Intersect(await DrivesOfAsync(devices[1])), Is.EqualTo(new[] { locationDrive }),
            "Location's token is a client of Location, with its grants only");
    }

    [Test]
    public async Task AnAppThatCannotSignInGetsTheReasonAndTheOthersGoOn()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var (chat, _) = await AppWithItsOwnDriveAsync(frodo);
        var (revoked, _) = await AppWithItsOwnDriveAsync(frodo);
        var (keyless, _) = await AppWithItsOwnDriveAsync(frodo);
        var (signedIn, _) = await AppWithItsOwnDriveAsync(frodo);
        var revoke = await frodo.RefitFor<IRefitOwnerAppRegistration>().RevokeApp(new GetAppRequest { AppId = revoked.AppId });
        Assert.That(revoke.IsSuccessStatusCode, Is.True, $"RevokeApp: {revoke.StatusCode}");
        var unregistered = Guid.NewGuid().ToString();

        var keyPair = NewKeyPair();
        var request = ZkAppSteps.SignInRequest(chat.AppId, keyPair);
        request.AlsoApps = $"{unregistered},{revoked.AppId},{keyless.AppId},{signedIn.AppId}";
        var returnUrl = AssertRedirectsToConsent(await AuthorizeAsync(Host, frodo, request));

        var (chatKey, chatLocked) = await ZkAppSteps.BackfillAsync(frodo, chat.AppId, zkMasterKey);
        var (signedInKey, signedInLocked) = await ZkAppSteps.BackfillAsync(frodo, signedIn.AppId, zkMasterKey);
        await GiveConsentAsync(Host, frodo, returnUrl, ZkAppSteps.SealToSignIn(chatKey, keyPair), chatLocked,
            alsoAppsZkAppKeys: new Dictionary<string, AlsoAppZkAppKey>
            {
                // keyless's key is left out, as the consent page does with one it couldn't open
                [signedIn.AppId.ToString()] = new() { Sealed = ZkAppSteps.SealToSignIn(signedInKey, keyPair), Locked = signedInLocked },
            });

        var (token, exchangeSecret) = await CompleteAsync(frodo, keyPair, request);

        Assert.That(token.Base64ClientAuthTokenCipher, Is.Not.Null, "the primary app signs in whatever the others do");
        Assert.That(token.Apps!.Select(a => (a.ClientId, a.Error)), Is.EqualTo(new[]
        {
            (unregistered, (string?)YouAuthDefaults.ErrorAppNotRegistered),
            (revoked.AppId.ToString(), YouAuthDefaults.ErrorAppRevoked),
            (keyless.AppId.ToString(), YouAuthDefaults.ErrorZkAppKeyMissing),
            (signedIn.AppId.ToString(), null),
        }));
        Assert.That(token.Apps.Where(a => a.Error != null).Select(a => a.Base64ClientAuthTokenCipher), Is.All.Null,
            "no token without its key, nor for an app that can't have one");
        Assert.That(await frodo.Admin.IsAppRevoked(revoked.AppId), Is.True);

        var (authToken, sharedSecret) = OpenAppToken(token.Apps[3], exchangeSecret);
        var device = AppSession.FromToken(frodo, signedIn.AppId, authToken, sharedSecret);
        Assert.That((await device.Auth.GetSecurityContext()).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task RevokingOneAppLeavesTheOthersSignedIn()
    {
        var frodo = await LoginAsOwner();
        var (chat, _) = await AppWithItsOwnDriveAsync(frodo);
        var (location, _) = await AppWithItsOwnDriveAsync(frodo);

        var keyPair = NewKeyPair();
        var request = ZkAppSteps.SignInRequest(chat.AppId, keyPair, wantsZkAppKey: false);
        request.AlsoApps = location.AppId.ToString();
        await GiveConsentAsync(Host, frodo, AssertRedirectsToConsent(await AuthorizeAsync(Host, frodo, request)));
        var (token, exchangeSecret) = await CompleteAsync(frodo, keyPair, request);

        Assert.That(token.ZkAppKey, Is.Null, "no key asked for, none given");
        Assert.That(token.Apps!.Single().ZkAppKey, Is.Null);
        var (chatAuth, chatSecret) = OpenAppToken(token, exchangeSecret);
        var (locationAuth, locationSecret) = OpenAppToken(token.Apps.Single(), exchangeSecret);
        var chatDevice = AppSession.FromToken(frodo, chat.AppId, chatAuth, chatSecret);
        var locationDevice = AppSession.FromToken(frodo, location.AppId, locationAuth, locationSecret);

        var revoke = await frodo.RefitFor<IRefitOwnerAppRegistration>().RevokeApp(new GetAppRequest { AppId = location.AppId });
        Assert.That(revoke.IsSuccessStatusCode, Is.True, $"RevokeApp: {revoke.StatusCode}");

        Assert.That((await locationDevice.Auth.GetSecurityContext()).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await chatDevice.Auth.GetSecurityContext()).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    /// <summary>An app on the identity's own host signs in without a consent page; one that signs in as other apps too can't.</summary>
    [Test]
    public async Task SigningInAsOtherAppsAlwaysShowsTheConsentPage()
    {
        var frodo = await LoginAsOwner();
        var (owners, _) = await AppWithItsOwnDriveAsync(frodo);
        var (other, _) = await AppWithItsOwnDriveAsync(frodo);

        var request = ZkAppSteps.SignInRequest(owners.AppId, NewKeyPair(), wantsZkAppKey: false);
        request.RedirectUri = $"https://{frodo.Identity.DomainName}/apps/owners/callback";
        AssertRedirectsTo(await AuthorizeAsync(Host, frodo, request), request.RedirectUri);

        request.AlsoApps = other.AppId.ToString();
        var returnUrl = AssertRedirectsToConsent(await AuthorizeAsync(Host, frodo, request));
        Assert.That(returnUrl.AlsoApps, Is.EqualTo(other.AppId.ToString()));
    }

    [Test]
    public async Task AlsoAppsIsOnlyForAnAppAndNeverNamesItself()
    {
        var frodo = await LoginAsOwner();
        var (chat, _) = await AppWithItsOwnDriveAsync(frodo);

        var itself = ZkAppSteps.SignInRequest(chat.AppId, NewKeyPair(), wantsZkAppKey: false);
        itself.AlsoApps = $"{Guid.NewGuid()},{chat.AppId}";
        Assert.That((await AuthorizeAsync(Host, frodo, itself)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var tooMany = ZkAppSteps.SignInRequest(chat.AppId, NewKeyPair(), wantsZkAppKey: false);
        tooMany.AlsoApps = string.Join(",", Enumerable.Range(0, YouAuthDefaults.MaxAlsoApps + 1).Select(_ => Guid.NewGuid()));
        Assert.That((await AuthorizeAsync(Host, frodo, tooMany)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var domain = DomainRequest(Domain, DomainCallback);
        domain.AlsoApps = chat.AppId.ToString();
        var refused = AssertRedirectsTo(await AuthorizeAsync(Host, frodo, domain), DomainCallback);
        Assert.That(refused[YouAuthDefaults.Error], Is.EqualTo(YouAuthDefaults.ErrorInvalidRequest));
    }

    //

    private static async Task<(AppSession App, TargetDrive Drive)> AppWithItsOwnDriveAsync(OwnerSession owner)
    {
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "App's own", allowAnonymousReads: false);
        return (await AppSession.SetupAsync(owner, drive, DrivePermission.Read), drive);
    }

    /// <summary>Authorize again once consent is given, and exchange the code for the token response, as the device does.</summary>
    private async Task<(YouAuthTokenResponse Token, Odin.Core.SensitiveByteArray ExchangeSecret)> CompleteAsync(
        OwnerSession owner, KeyPair keyPair, YouAuthAuthorizeRequest request)
    {
        var response = await AuthorizeAsync(Host, owner, request);
        AssertRedirectsTo(response, request.RedirectUri);
        return await ExchangeTokenAsync(Host, owner.Identity.DomainName, keyPair, response.GetHeaderValue("Location")!);
    }

    private static async Task<IEnumerable<TargetDrive>> DrivesOfAsync(AppSession app)
    {
        var response = await app.Auth.GetSecurityContext();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        return response.Content!.PermissionContext.PermissionGroups.SelectMany(g => g.DriveGrants)
            .Select(g => g.PermissionedDrive.Drive)
            .ToList();
    }
}
