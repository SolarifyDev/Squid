using System.Globalization;
using System.Security.Claims;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Message.Constants;

namespace Squid.Core.Services.Authentication;

public sealed class JwtSessionValidator : IJwtSessionValidator
{
    private const string InvalidTokenMessage = "Invalid authentication token.";
    private const string SessionRevokedMessage = "Your session is no longer valid. Please sign in again.";
    private const string TwoFactorRequiredMessage = "Two-factor authentication is required. Please sign in again to enroll or verify your second factor.";

    private readonly IRepository _repository;

    public JwtSessionValidator(IRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }

    public async Task<JwtSessionValidationResult> ValidateAsync(ClaimsPrincipal principal, CancellationToken ct = default)
    {
        var userIdValue = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userIdValue)
            || !int.TryParse(userIdValue, NumberStyles.None, CultureInfo.InvariantCulture, out var userId))
        {
            return JwtSessionValidationResult.Failed(TwoFactorErrorKinds.SessionRevoked, InvalidTokenMessage);
        }

        var settingsQuery = _repository.QueryNoTracking<AuthenticationSettings>(s => s.Id == AuthenticationSettings.SingletonId);
        var mfaQuery = _repository.QueryNoTracking<UserAccountMfa>(m => m.UserAccountId == userId);
        var policyQuery = _repository.QueryNoTracking<UserTwoFactorPolicy>(p => p.UserAccountId == userId);

        var session = await _repository.QueryNoTracking<UserAccount>(u => u.Id == userId)
            .Select(u => new
            {
                u.IsDisabled,
                u.IsService,
                u.IsSystem,
                u.MustChangePassword,
                u.SignInVersion,
                RequireTwoFactor = settingsQuery.Select(s => s.RequireTwoFactor).FirstOrDefault(),
                UserPolicyMode = policyQuery.Select(p => p.PolicyMode).FirstOrDefault(),
                Factor = mfaQuery.Select(m => new { Enabled = m.EnabledAt != null, m.ReenrollmentRequired }).FirstOrDefault()
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (session == null || session.IsDisabled || session.IsService || session.IsSystem)
            return JwtSessionValidationResult.Failed(TwoFactorErrorKinds.SessionRevoked, SessionRevokedMessage);

        var requiredByPolicy = MfaServiceSupport.IsTwoFactorRequiredForUser(session.RequireTwoFactor, session.UserPolicyMode);
        var mfaMustBeVerified = requiredByPolicy || session.Factor?.Enabled == true || session.Factor?.ReenrollmentRequired == true;

        var signInVersionClaim = principal.FindFirst(SquidClaimTypes.SignInVersion);
        if (signInVersionClaim != null)
        {
            if (!int.TryParse(signInVersionClaim.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var tokenSignInVersion)
                || tokenSignInVersion != session.SignInVersion)
            {
                return JwtSessionValidationResult.Failed(TwoFactorErrorKinds.SessionRevoked, SessionRevokedMessage);
            }
        }
        else
        {
            if (mfaMustBeVerified)
                return JwtSessionValidationResult.Failed(TwoFactorErrorKinds.TwoFactorRequired, TwoFactorRequiredMessage);

            if (session.SignInVersion != 0)
                return JwtSessionValidationResult.Failed(TwoFactorErrorKinds.SessionRevoked, SessionRevokedMessage);
        }

        if (mfaMustBeVerified)
        {
            if (session.MustChangePassword)
                return JwtSessionValidationResult.Failed(TwoFactorErrorKinds.SessionRevoked, SessionRevokedMessage);

            if (!AuthMethodClaims.HasAuthMethod(principal, AuthMethodValues.Mfa))
                return JwtSessionValidationResult.Failed(TwoFactorErrorKinds.TwoFactorRequired, TwoFactorRequiredMessage);

            if (session.Factor?.Enabled != true || session.Factor.ReenrollmentRequired)
                return JwtSessionValidationResult.Failed(TwoFactorErrorKinds.TwoFactorRequired, TwoFactorRequiredMessage);
        }

        return JwtSessionValidationResult.Valid;
    }
}
