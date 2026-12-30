using System;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core.Exceptions;
using Odin.Core.Http;
using Odin.Services.Configuration;
using Refit;

namespace Odin.Services.Registry.Registration;

#nullable enable

/// <summary>
/// A code the invitation-code service let a signup use, with what it carries.
/// </summary>
/// <param name="PlanId">The hosting plan the code gives the new identity; null for none. Absent from older
/// services, which reads as null.</param>
/// <param name="QuotaBytes">What the plan gives (docs/hosting-plans.md): its quota, stored on the new identity;
/// null leaves it the host's default</param>
/// <param name="PublicWebPresence">What the plan gives: a public home page or not; null leaves it as signup
/// would without a plan</param>
/// <param name="EmailEnabled">What the plan gives: email or not; null leaves it the host's default</param>
/// <param name="EmailAliasLimit">What the plan gives: how many email aliases; null leaves it the host's default</param>
/// <remarks>The service may still send the code's older enablePublicWebPresence; it is ignored.</remarks>
public record InvitationCodeUse(string Code, string? Owner, string Source, string? PlanId = null, long? QuotaBytes = null,
    bool? PublicWebPresence = null, bool? EmailEnabled = null, int? EmailAliasLimit = null)
{
    public RegistrationInvitation ToRegistrationInvitation() => new(Code, Owner, Source);
    public SignupPlan ToSignupPlan() => new(PlanId, QuotaBytes, PublicWebPresence, EmailEnabled, EmailAliasLimit);
}

/// <param name="Identity">Who is signing up, sent with a use only: the service keeps it on the use, for its channel
/// pages, and starts their subscription to the code's plan. Older services ignore it.</param>
internal record InvitationCodeRequest(string Code, string? Identity = null);
internal record InvitationCodeValidateResponse(bool Valid);
internal record InvitationCodeUseResponse(bool Used, InvitationCodeUse? Code);

/// <summary>
/// The invitation-code service's API, homebase-id/raven-hosting; its README has the details.
/// </summary>
internal interface IInvitationCodeApi
{
    [Post("/api/v1/invitation-codes/validate")]
    Task<InvitationCodeValidateResponse> Validate([Body] InvitationCodeRequest request);

    [Post("/api/v1/invitation-codes/use")]
    Task<InvitationCodeUseResponse> Use([Body] InvitationCodeRequest request);

    [Post("/api/v1/invitation-codes/undo-use")]
    Task UndoUse([Body] InvitationCodeRequest request);
}

/// <summary>
/// odin-core's one plug point into the invitation-code service, homebase-id/raven-hosting (#1908): signup checks a
/// code, uses it, and gives the use back if registering fails. On only when Registry:InvitationCodeService:Url and
/// :ApiKey are both set and the URL is https (or loopback); anything else is off, with an error logged when this is created.
/// </summary>
public class InvitationCodeServiceClient
{
    private const string ApiKeyHeader = "Odin-Api-Key";

    // A code is 12 Crockford base32 characters; the service also reads O as 0 and I, L as 1, and ignores
    // dashes and spaces. Anything else cannot be a code, and is refused without calling the service.
    private const int CodeLength = 12;
    private const int MaxInputLength = 32;
    private const string CodeCharacters = "0123456789ABCDEFGHIJKLMNOPQRSTVWXYZ";

    private readonly IDynamicHttpClientFactory _httpClientFactory;
    private readonly ILogger<InvitationCodeServiceClient> _logger;
    private readonly Uri? _baseUri;
    private readonly string _apiKey;

    public InvitationCodeServiceClient(
        OdinConfiguration configuration,
        IDynamicHttpClientFactory httpClientFactory,
        ILogger<InvitationCodeServiceClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _apiKey = configuration.Registry.InvitationCodeServiceApiKey;

        var url = configuration.Registry.InvitationCodeServiceUrl;
        if (url == "")
        {
            return;
        }

        if (_apiKey == "")
        {
            logger.LogError("Invitation codes and the sign-up guard are OFF: Registry:InvitationCodeService:Url is set but :ApiKey is not");
        }
        else if (!TryParseSafeUrl(url, out var baseUri))
        {
            logger.LogError("Invitation codes and the sign-up guard are OFF: Registry:InvitationCodeService:Url must be https (or loopback), " +
                            "so the key is never sent in clear: {url}", url);
        }
        else
        {
            _baseUri = baseUri;
        }
    }

    public bool IsEnabled => _baseUri != null;

    /// <summary>
    /// The service's API <typeparamref name="T"/>, with the key. Only when <see cref="IsEnabled"/>. The sign-up guard is
    /// on the same service and uses this too (<see cref="SignupGuardClient"/>).
    /// </summary>
    internal T CreateApi<T>()
    {
        var httpClient = _httpClientFactory.CreateClient($"{nameof(InvitationCodeServiceClient)}:{_baseUri!.Host}");
        httpClient.BaseAddress = _baseUri;
        httpClient.Timeout = TimeSpan.FromSeconds(10);
        httpClient.DefaultRequestHeaders.Add(ApiKeyHeader, _apiKey);
        return RestService.For<T>(httpClient);
    }

    /// <summary>
    /// Whether the input has the shape of a code at all. Checked before every call, so garbage costs nothing.
    /// </summary>
    public static bool LooksLikeCode(string? input)
    {
        if (string.IsNullOrEmpty(input) || input.Length > MaxInputLength)
        {
            return false;
        }

        var count = 0;
        foreach (var c in input.ToUpperInvariant())
        {
            if (c is '-' or ' ')
            {
                continue;
            }
            if (!CodeCharacters.Contains(c))
            {
                return false;
            }
            count++;
        }

        return count == CodeLength;
    }

    /// <summary>
    /// Whether the code exists and has a use left
    /// </summary>
    /// <exception cref="OdinRetryLaterException">The service could not be asked: a good code is not called a bad one</exception>
    public async Task<bool> IsValidAsync(string code)
    {
        return CanBeAsked(code) && Answered(await TryCallAsync("validate", code, (api, request) => api.Validate(request))).Valid;
    }

    /// <summary>
    /// Takes one use of the code for the identity signing up and returns what it carries; null if it has none left
    /// or does not exist
    /// </summary>
    /// <exception cref="OdinRetryLaterException">The service could not be asked: a good code is not called a bad one</exception>
    public async Task<InvitationCodeUse?> TryUseAsync(string code, string? identity = null)
    {
        if (!CanBeAsked(code))
        {
            return null;
        }
        var response = Answered(await TryCallAsync("use", code, (api, request) => api.Use(request), identity));
        return response.Used ? response.Code : null;
    }

    /// <summary>
    /// Gives back the code's latest use, for a signup that failed after taking it. A failure here only leaks
    /// that use, so it is logged rather than thrown. The identity says whose signup failed: others may use the same code.
    /// </summary>
    public Task TryUndoUseAsync(string code, string identity)
    {
        return TryCallAsync("undo-use", code, async (api, request) =>
        {
            await api.UndoUse(request);
            return true;
        }, identity);
    }

    //

    private bool CanBeAsked(string code) => IsEnabled && LooksLikeCode(code);

    // How long a visitor is told to wait when the service cannot be asked
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>The service's answer; null is that there was none</summary>
    /// <exception cref="OdinRetryLaterException">There was none</exception>
    internal static T Answered<T>(T? answer) where T : class =>
        answer ?? throw new OdinRetryLaterException("Sign-ups are not available right now. Try again in a few minutes.",
            HttpStatusCode.ServiceUnavailable, RetryAfter);

    // Every call goes through here: input that cannot be a code is refused without a call, and a failing
    // service is logged as an error and answered with null
    private async Task<T?> TryCallAsync<T>(string what, string code,
        Func<IInvitationCodeApi, InvitationCodeRequest, Task<T>> call, string? identity = null)
    {
        if (!CanBeAsked(code))
        {
            return default;
        }

        try
        {
            return await call(CreateApi<IInvitationCodeApi>(), new InvitationCodeRequest(code, identity));
        }
        catch (Exception e)
        {
            // Any failure, not only the expected ones (unreachable, non-2xx, unreadable answer): a signup must
            // never fail, or lose its cleanup, because the service misbehaved
            _logger.LogError(e, "Invitation-code {what} failed; the invitation-code service is enabled but failing", what);
            return default;
        }
    }

    //

    // https, or http to loopback, so the key is never sent in clear. Refit puts any path the URL has
    // (configuration trims its trailing /) in front of each request's.
    private static bool TryParseSafeUrl(string url, out Uri? baseUri)
    {
        baseUri = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            return false;
        }

        baseUri = uri;
        return true;
    }
}
