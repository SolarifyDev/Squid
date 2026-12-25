namespace Squid.Message.Constants;

public static class LoginStages
{
    public const string Authenticated = "authenticated";
    public const string PasswordChangeRequired = "password-change-required";
    public const string EnrollmentRequired = "enrollment-required";
    public const string MfaRequired = "mfa-required";
}

public static class MfaFactorTypes
{
    public const string Totp = "totp";
}

public static class AuthMethodValues
{
    public const string Password = "pwd";
    public const string Mfa = "mfa";
}

public static class TwoFactorErrorKinds
{
    public const string TwoFactorRequired = "TwoFactorRequired";
    public const string SessionRevoked = "SessionRevoked";
    public const string MfaChallengeInvalid = "MfaChallengeInvalid";
    public const string MfaChallengeExpired = "MfaChallengeExpired";
    public const string MfaChallengeLocked = "MfaChallengeLocked";
    public const string MfaVerificationFailed = "MfaVerificationFailed";
    public const string MfaRateLimited = "MfaRateLimited";
    public const string MfaMasterKeyRequired = "MfaMasterKeyRequired";
    public const string MfaNotEnrolled = "MfaNotEnrolled";
    public const string MfaAlreadyEnrolled = "MfaAlreadyEnrolled";
    public const string MfaDisableForbiddenByPolicy = "MfaDisableForbiddenByPolicy";
    public const string MfaUnsupportedFactor = "MfaUnsupportedFactor";
    public const string MfaNotSupportedForAccount = "MfaNotSupportedForAccount";
    public const string MfaSelfResetNotAllowed = "MfaSelfResetNotAllowed";
    public const string AuthenticationSettingsConcurrentChange = "AuthenticationSettingsConcurrentChange";
}
