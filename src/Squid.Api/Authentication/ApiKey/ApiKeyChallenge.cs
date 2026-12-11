using Squid.Message.Constants;
using Squid.Message.Enums.Account;

namespace Squid.Api.Authentication.ApiKey;

/// <summary>
/// The <c>WWW-Authenticate</c> value a 401 carries when an API key (<c>X-API-KEY</c> or bearer) was presented and rejected (RFC 6750 §3 error attributes).
/// Only "expired" is told apart: unknown, disabled and disabled-owner keys share one description so the header is no oracle for which exist.
/// </summary>
public static class ApiKeyChallenge
{
    public const string ExpiredDescription = "The API key has expired";
    public const string InvalidDescription = "The API key is not valid";

    public static string HeaderValue(ApiKeyAuthenticationOutcome outcome) => $"{AuthenticationSchemeConstants.ApiKeyAuthenticationScheme} error=\"invalid_token\", error_description=\"{Describe(outcome)}\"";

    public static string Describe(ApiKeyAuthenticationOutcome outcome) => outcome == ApiKeyAuthenticationOutcome.Expired ? ExpiredDescription : InvalidDescription;
}

/// <summary>The authentication failure for a presented-but-rejected key; the challenge turns it into the header. Other failures (e.g. a cache outage) add no header.</summary>
public sealed class ApiKeyRejectedException : InvalidOperationException
{
    public ApiKeyRejectedException(ApiKeyAuthenticationOutcome outcome) : base(ApiKeyChallenge.Describe(outcome))
    {
        Outcome = outcome;
    }

    public ApiKeyAuthenticationOutcome Outcome { get; }
}
