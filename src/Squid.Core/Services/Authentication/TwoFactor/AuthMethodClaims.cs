using System.Globalization;
using System.Security.Claims;
using Squid.Message.Constants;

namespace Squid.Core.Services.Authentication.TwoFactor;

internal static class AuthMethodClaims
{
    // ASP.NET Core JwtBearer's default inbound claim map translates JWT "amr" into this URI.
    private const string MappedAuthMethodClaimType = "http://schemas.microsoft.com/claims/authnmethodsreferences";

    public static bool HasAuthMethod(ClaimsPrincipal principal, string expectedMethod)
    {
        if (principal == null)
            return false;

        foreach (var claim in principal.Claims)
        {
            if ((string.Equals(claim.Type, SquidClaimTypes.AuthMethod, StringComparison.Ordinal)
                    || string.Equals(claim.Type, MappedAuthMethodClaimType, StringComparison.Ordinal))
                && string.Equals(claim.Value, expectedMethod, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static VerifiedMfaSession TryExtractVerifiedMfa(ClaimsPrincipal principal)
    {
        if (!HasAuthMethod(principal, AuthMethodValues.Mfa))
            return null;

        var factorType = principal.FindFirst(SquidClaimTypes.MfaFactor)?.Value;
        if (string.IsNullOrWhiteSpace(factorType))
            factorType = MfaFactorTypes.Totp;

        var authTime = long.TryParse(principal.FindFirst(SquidClaimTypes.AuthTime)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var unixSeconds)
            ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds)
            : DateTimeOffset.UtcNow;

        return new VerifiedMfaSession(factorType, authTime);
    }
}
