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

public static class MfaChallengePurposes
{
    public const string PasswordChange = "password_change";
    public const string Enrollment = "enrollment";
    public const string LoginVerify = "login_verify";
}

public static class MfaRateLimitScopes
{
    public const string Account = "account";
    public const string Ip = "ip";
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
}
