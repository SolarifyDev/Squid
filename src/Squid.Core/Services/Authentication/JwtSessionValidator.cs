using System.Globalization;
using System.Security.Claims;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Message.Constants;

namespace Squid.Core.Services.Authentication;

public sealed class JwtSessionValidator : IJwtSessionValidator
{
    // ASP.NET Core JwtBearer's default inbound claim map translates JWT "amr" into this URI.
    private const string MappedAuthMethodClaimType = "http://schemas.microsoft.com/claims/authnmethodsreferences";

    private const string InvalidTokenMessage = "Invalid authentication token.";
    private const string SessionRevokedMessage = "Your session is no longer valid. Please sign in again.";
    private const string TwoFactorRequiredMessage = "Two-factor authentication is required by instance policy. Please sign in again to enroll or verify your authenticator.";

    private readonly IRepository _repository;
    private readonly TwoFactorAuthenticationSetting _setting;

    public JwtSessionValidator(IRepository repository, TwoFactorAuthenticationSetting setting)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _setting = setting ?? new TwoFactorAuthenticationSetting();
    }

    public async Task<JwtSessionValidationResult> ValidateAsync(ClaimsPrincipal principal, CancellationToken ct = default)
    {
        var userIdValue = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userIdValue)
            || !int.TryParse(userIdValue, NumberStyles.None, CultureInfo.InvariantCulture, out var userId))
        {
            return JwtSessionValidationResult.Failed(SessionRevokedException.ErrorKind, InvalidTokenMessage);
        }

        var user = await _repository.QueryNoTracking<UserAccount>(u => u.Id == userId)
            .Select(u => new { u.IsDisabled, u.IsService, u.IsSystem, u.MustChangePassword, u.SignInVersion })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (user == null || user.IsDisabled || user.IsService || user.IsSystem)
            return JwtSessionValidationResult.Failed(SessionRevokedException.ErrorKind, SessionRevokedMessage);

        var settings = await _repository.QueryNoTracking<AuthenticationSettings>(s => s.Id == AuthenticationSettings.SingletonId)
            .Select(s => new { s.RequireTwoFactor, s.TwoFactorPolicyVersion })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var requireTwoFactor = settings?.RequireTwoFactor == true;

        var signInVersionClaim = principal.FindFirst(SquidClaimTypes.SignInVersion);
        if (signInVersionClaim != null)
        {
            if (!int.TryParse(signInVersionClaim.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var tokenSignInVersion)
                || tokenSignInVersion != user.SignInVersion)
            {
                return JwtSessionValidationResult.Failed(SessionRevokedException.ErrorKind, SessionRevokedMessage);
            }
        }
        else
        {
            if (requireTwoFactor)
                return JwtSessionValidationResult.Failed(TwoFactorRequiredException.ErrorKind, TwoFactorRequiredMessage);

            if (user.SignInVersion != 0)
                return JwtSessionValidationResult.Failed(SessionRevokedException.ErrorKind, SessionRevokedMessage);
        }

        if (requireTwoFactor)
        {
            if (user.MustChangePassword)
                return JwtSessionValidationResult.Failed(SessionRevokedException.ErrorKind, SessionRevokedMessage);

            if (!HasAuthMethod(principal, AuthMethodValues.Mfa))
                return JwtSessionValidationResult.Failed(TwoFactorRequiredException.ErrorKind, TwoFactorRequiredMessage);

            if (_setting.EnforcePolicyVersionOnSession)
            {
                var policyVersionClaim = principal.FindFirst(SquidClaimTypes.MfaPolicyVersion)?.Value;
                if (string.IsNullOrEmpty(policyVersionClaim)
                    || !long.TryParse(policyVersionClaim, NumberStyles.None, CultureInfo.InvariantCulture, out var tokenPolicyVersion)
                    || tokenPolicyVersion < settings.TwoFactorPolicyVersion)
                {
                    return JwtSessionValidationResult.Failed(TwoFactorRequiredException.ErrorKind, TwoFactorRequiredMessage);
                }
            }

            var hasActiveEnrollment = await _repository
                .AnyAsync<UserAccountMfa>(m => m.UserAccountId == userId && m.EnabledAt != null, ct)
                .ConfigureAwait(false);

            if (!hasActiveEnrollment)
                return JwtSessionValidationResult.Failed(TwoFactorRequiredException.ErrorKind, TwoFactorRequiredMessage);
        }

        return JwtSessionValidationResult.Valid;
    }

    private static bool HasAuthMethod(ClaimsPrincipal principal, string expectedMethod)
    {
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
}
