using System;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core.Exceptions;
using Odin.Core.Time;
using Odin.Core.Util;
using Odin.Services.Configuration;
using Refit;

namespace Odin.Services.Registry.Registration;

#nullable enable

/// <summary>What a visitor asking to sign up is told. Never which limit was reached, nor its number.</summary>
public enum SignupAnswer
{
    /// <summary>They can sign up</summary>
    Pass,

    /// <summary>Too many are signing up, whoever they are: try again later</summary>
    Busy,

    /// <summary>They have signed up too often: try again later</summary>
    Later,

    /// <summary>The guard could not be asked: try again in a few minutes</summary>
    Unavailable,
}

/// <param name="PassId">What creating this one name needs; a secret of the visitor's. Null without the guard</param>
public record SignupPass(SignupAnswer Answer, string? PassId = null, UnixTimeUtc? ExpiresAt = null);

/// <summary>What the sign-up page needs to know as it opens. The codes only mean something when they can sign up.</summary>
/// <param name="InvitationCodeNeeded">Signing up takes an invitation code</param>
/// <param name="TakesInvitationCodes">One can be entered, needed or not, and must be valid</param>
public record SignupCheck(SignupAnswer Answer, bool InvitationCodeNeeded, bool TakesInvitationCodes);

/// <summary>
/// The plan a new identity starts on, its invitation code's or the one for having none, with what it gives now
/// (docs/hosting-plans.md)
/// </summary>
public record SignupPlan(string? PlanId, long? QuotaBytes, bool? PublicWebPresence, bool? EmailEnabled, int? EmailAliasLimit);

internal record SignupGuardCheckRequest(string Ip, string Server, string? PassId);
internal record SignupGuardPassRequest(string Domain, string Ip, string Server, bool OwnDomain, string? PassId, string? InvitationCode);
internal record SignupGuardUseRequest(string? PassId, string Domain, string Server, bool WithoutCode = false);
internal record SignupGuardPassResponse(string? Answer, string? PassId = null, UnixTimeUtc? ExpiresAt = null);
// A service from before codes could be optional does not say, and they always are required there
internal record SignupGuardCheckResponse(string? Answer, bool CodeRequired = true);
internal record SignupGuardValidateResponse(bool Valid);
internal record SignupGuardUseResponse(bool Used, SignupPlan? Plan = null);
internal record SignupGuardCodeRequest(string Server);
internal record SignupGuardCodeResponse(bool Required = true);

/// <summary>
/// The sign-up guard's API, homebase-id/raven-hosting; its README has the details.
/// </summary>
internal interface ISignupGuardApi
{
    [Post("/api/v1/signup-guard/check")]
    Task<SignupGuardCheckResponse> Check([Body] SignupGuardCheckRequest request);

    [Post("/api/v1/signup-guard/request")]
    Task<SignupGuardPassResponse> Request([Body] SignupGuardPassRequest request);

    [Post("/api/v1/signup-guard/validate")]
    Task<SignupGuardValidateResponse> Validate([Body] SignupGuardUseRequest request);

    [Post("/api/v1/signup-guard/use")]
    Task<SignupGuardUseResponse> Use([Body] SignupGuardUseRequest request);

    [Post("/api/v1/signup-guard/invitation-code")]
    Task<SignupGuardCodeResponse> InvitationCode([Body] SignupGuardCodeRequest request);

    [Post("/api/v1/signup-guard/undo-use")]
    Task UndoUse([Body] SignupGuardUseRequest request);
}

/// <summary>
/// Limits how many identities can be created, by asking the sign-up guard for a pass (docs/signup-guard.md). The guard is
/// part of the invitation-code service, so it is on wherever <see cref="InvitationCodeServiceClient"/> is, and has the
/// limits and whether they refuse anyone. Without the service nothing is asked and everyone may sign up.
/// </summary>
/// <remarks>
/// Unlike an invitation code, a service that fails is not a "no": the visitor is told to try again, and nothing is created
/// meanwhile, or knocking the service over would lift the limits.
/// </remarks>
public class SignupGuardClient(
    InvitationCodeServiceClient service,
    OdinConfiguration configuration,
    ILogger<SignupGuardClient> logger)
{
    /// <summary>
    /// Whether the visitor could sign up now, for the page to show its form or not. Counts nothing, and promises nothing.
    /// With a pass that is still good they can go on, whatever the limits are at. In the same call, since the page waits for
    /// both: what <see cref="IsCodeRequiredAsync"/> says.
    /// </summary>
    public async Task<(SignupAnswer Answer, bool CodeRequired)> CheckAsync(string ip, string? passId)
    {
        if (!service.IsEnabled)
        {
            return (SignupAnswer.Pass, true);
        }
        var response = await TryCallAsync("check", api => api.Check(new SignupGuardCheckRequest(ip, Server, passId)))
                       ?? new SignupGuardCheckResponse(null);
        return (ToAnswer(response.Answer), response.CodeRequired);
    }

    /// <summary>
    /// Whether signing up on this host takes an invitation code: a switch on the service's admin page. Only the service can
    /// waive it, so without one the answer is yes.
    /// </summary>
    /// <exception cref="OdinRetryLaterException">The service could not be asked</exception>
    public async Task<bool> IsCodeRequiredAsync()
    {
        if (!service.IsEnabled)
        {
            return true;
        }
        var response = await TryCallAsync("invitation-code", async api =>
        {
            try
            {
                return await api.InvitationCode(new SignupGuardCodeRequest(Server));
            }
            catch (ApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                // A service from before the switch, where they always are
                return new SignupGuardCodeResponse();
            }
        });
        return InvitationCodeServiceClient.Answered(response).Required;
    }

    /// <summary>
    /// Asks for the pass that creating this name needs, which counts. Again with a pass that is still good for the name
    /// gives the same one.
    /// </summary>
    public async Task<SignupPass> RequestAsync(AsciiDomainName domain, bool ownDomain, string ip, string? passId, string? invitationCode)
    {
        if (!service.IsEnabled)
        {
            return new SignupPass(SignupAnswer.Pass);
        }
        var response = await TryCallAsync("request", api => api.Request(
            new SignupGuardPassRequest(domain.DomainName, ip, Server, ownDomain, passId, invitationCode)));
        return new SignupPass(ToAnswer(response?.Answer), response?.PassId, response?.ExpiresAt);
    }

    /// <summary>Makes sure the pass is good for this name, without using it: before anything is made for a sign-up.</summary>
    /// <exception cref="OdinClientException">It is not</exception>
    /// <exception cref="OdinRetryLaterException">The service could not be asked</exception>
    public async Task AssertValidAsync(string? passId, AsciiDomainName domain)
    {
        if (service.IsEnabled)
        {
            var request = new SignupGuardUseRequest(passId, domain.DomainName, Server);
            Assert(InvitationCodeServiceClient.Answered(await TryCallAsync("validate", api => api.Validate(request))).Valid);
        }
    }

    /// <summary>Uses the pass up, for creating the identity it was given for.</summary>
    /// <param name="withoutCode">No invitation code gives them a plan</param>
    /// <returns>The plan they start on without a code; null with one, without the service, or when it has none for them</returns>
    /// <exception cref="OdinClientException">It is not good for this name, or was used</exception>
    /// <exception cref="OdinRetryLaterException">The service could not be asked</exception>
    public async Task<SignupPlan?> UseAsync(string? passId, AsciiDomainName domain, bool withoutCode)
    {
        if (!service.IsEnabled)
        {
            return null;
        }
        var response = await TryCallAsync("use",
            api => api.Use(new SignupGuardUseRequest(passId, domain.DomainName, Server, withoutCode)));
        if (response == null)
        {
            // It may have been used without us hearing so, and they are about to be told to try again
            await TryUndoUseAsync(passId, domain, withoutCode);
        }
        var answer = InvitationCodeServiceClient.Answered(response);
        Assert(answer.Used);
        return answer.Plan;
    }

    /// <summary>
    /// Gives the pass back, for a sign-up that failed after using it. Without a pass too, as in Watch only: the service
    /// counts the identity as made until it hears otherwise. A failure here is only logged.
    /// </summary>
    /// <param name="withoutCode">As for <see cref="UseAsync"/>: the plan they started on is taken back too</param>
    public async Task TryUndoUseAsync(string? passId, AsciiDomainName domain, bool withoutCode)
    {
        if (service.IsEnabled)
        {
            await TryCallAsync("undo-use", async api =>
            {
                await api.UndoUse(new SignupGuardUseRequest(passId, domain.DomainName, Server, withoutCode));
                return "";
            });
        }
    }

    //

    // Which host, and so which region, the sign-up came to
    private string Server => configuration.Registry.ProvisioningDomain;

    // An answer from a newer service that this does not know is not taken for a yes
    private static SignupAnswer ToAnswer(string? answer) => answer switch
    {
        "pass" => SignupAnswer.Pass,
        "busy" => SignupAnswer.Busy,
        "later" => SignupAnswer.Later,
        _ => SignupAnswer.Unavailable,
    };

    private static void Assert(bool good)
    {
        if (!good)
        {
            throw new OdinClientException("This sign-up has run out of time. Ask for a new pass for the same name.",
                OdinClientErrorCode.SignupPassNotValid);
        }
    }

    // Null when the service failed, whatever the reason; it is logged
    private async Task<T?> TryCallAsync<T>(string what, Func<ISignupGuardApi, Task<T>> call) where T : class
    {
        try
        {
            return await call(service.CreateApi<ISignupGuardApi>());
        }
        catch (Exception e)
        {
            logger.LogError(e, "Sign-up guard {what} failed; nobody can sign up while it does", what);
            return null;
        }
    }
}
