using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Machines.Enrollment;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;

namespace Squid.Api.Authentication.ApiKey;

/// <summary>
/// Authenticates the <c>X-API-KEY</c> header, or an API key sent as <c>Authorization: Bearer API-…</c> (<see cref="BearerApiKey"/>). A presented key that is rejected fails (rather than yielding no result) so the challenge can say
/// why; the authorization policy only merges succeeded schemes, so a valid JWT on the same request still authenticates exactly as before.
/// </summary>
public class ApiKeyAuthenticationHandler : AuthenticationHandler<ApiKeyAuthenticationOptions>
{
    public const string HeaderName = "X-API-KEY";

    private readonly IApiKeyAuthenticationService _apiKeys;

    public ApiKeyAuthenticationHandler(IOptionsMonitor<ApiKeyAuthenticationOptions> options, ILoggerFactory logger, UrlEncoder encoder, IApiKeyAuthenticationService apiKeys) : base(options, logger, encoder)
    {
        _apiKeys = apiKeys;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var apiKey = PresentedKey();

        // A target enrollment ticket rides where installers send a key: it is the ticket scheme's, which only the registration routes accept.
        if (apiKey == null || TargetEnrollmentTicketCodec.LooksLikeTicket(apiKey)) return AuthenticateResult.NoResult();

        var result = await _apiKeys.AuthenticateKeyAsync(apiKey, Context.RequestAborted).ConfigureAwait(false);

        if (result.Outcome != ApiKeyAuthenticationOutcome.Authenticated)
            return AuthenticateResult.Fail(new ApiKeyRejectedException(result.Outcome));

        var claimsPrincipal = BuildPrincipal(result.Identity);
        var authenticationTicket = new AuthenticationTicket(claimsPrincipal, new AuthenticationProperties { IsPersistent = false }, Scheme.Name);

        Request.HttpContext.User = claimsPrincipal;

        return AuthenticateResult.Success(authenticationTicket);
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var result = await HandleAuthenticateOnceSafeAsync().ConfigureAwait(false);

        if (result.Failure is ApiKeyRejectedException rejected) Response.Headers.Append(HeaderNames.WWWAuthenticate, ApiKeyChallenge.HeaderValue(rejected.Outcome));

        await base.HandleChallengeAsync(properties).ConfigureAwait(false);
    }

    /// <summary>
    /// The <c>X-API-KEY</c> header exactly as before; only when it is absent or blank, a key sent as a bearer token. A request carrying both therefore
    /// authenticates with the header, as it always has (JwtBearer used to fail on the key-shaped token and the policy ignored that failure).
    /// </summary>
    private string PresentedKey()
    {
        var header = Request.Headers[HeaderName].ToString();

        return string.IsNullOrWhiteSpace(header) ? BearerApiKey.From(Request) : header;
    }

    private static ClaimsPrincipal BuildPrincipal(ApiKeyIdentityDto key)
    {
        var user = key.User;

        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString(CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Name, string.IsNullOrWhiteSpace(user.UserName) ? $"apikey_user_{user.Id}" : user.UserName),
            new Claim(SquidClaimTypes.ApiKeyId, key.KeyId.ToString(CultureInfo.InvariantCulture)),
            new Claim(SquidClaimTypes.ApiKeyKind, key.Kind.ToString())
        }, AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);

        return new ClaimsPrincipal(identity);
    }
}
