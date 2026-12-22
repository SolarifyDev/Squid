namespace Squid.Core.Services.Authentication.TwoFactor.Exceptions;

public sealed class TwoFactorRequiredException(string message = "Two-factor authentication is required by instance policy. Please sign in again to enroll or verify your authenticator.")
    : UnauthorizedAccessException(message)
{
    public const string ErrorKind = "TwoFactorRequired";
}

public sealed class SessionRevokedException(string message = "Your session is no longer valid. Please sign in again.")
    : UnauthorizedAccessException(message)
{
    public const string ErrorKind = "SessionRevoked";
}

public sealed class MfaChallengeInvalidException(string message = "The authentication challenge is invalid or has already been used.")
    : UnauthorizedAccessException(message)
{
    public const string ErrorKind = "MfaChallengeInvalid";
}

public sealed class MfaChallengeExpiredException(string message = "The authentication challenge has expired. Please sign in again.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = "MfaChallengeExpired";
}

public sealed class MfaChallengeLockedException(string message = "Too many failed verification attempts for this challenge. Please sign in again.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = "MfaChallengeLocked";
}

public sealed class MfaVerificationFailedException(string message = "The verification code is invalid.")
    : UnauthorizedAccessException(message)
{
    public const string ErrorKind = "MfaVerificationFailed";
}

public sealed class MfaRateLimitedException(int retryAfterSeconds = 60, string message = "Too many failed authentication attempts. Please wait before trying again.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = "MfaRateLimited";

    public int RetryAfterSeconds { get; } = Math.Max(1, retryAfterSeconds);
}

public sealed class MfaMasterKeyRequiredException(string message = "Two-factor authentication cannot be enabled because a strong at-rest encryption master key (Security:VariableEncryption:MasterKey) is not configured.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = "MfaMasterKeyRequired";
}

public sealed class MfaNotEnrolledException(string message = "Two-factor authentication must be enabled on your account before performing this action.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = "MfaNotEnrolled";
}

public sealed class MfaAlreadyEnrolledException(string message = "Two-factor authentication is already enabled on this account.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = "MfaAlreadyEnrolled";
}

public sealed class MfaDisableForbiddenByPolicyException(string message = "Two-factor authentication is required by instance policy and cannot be disabled.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = "MfaDisableForbiddenByPolicy";
}

public sealed class MfaUnsupportedFactorException(string factorType)
    : ArgumentException($"Unsupported two-factor authentication method '{factorType}'.")
{
    public const string ErrorKind = "MfaUnsupportedFactor";
}

public sealed class MfaNotSupportedForAccountException(string message = "Two-factor authentication is only available for interactive user accounts.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = "MfaNotSupportedForAccount";
}

public sealed class AuthenticationSettingsConcurrentChangeException()
    : InvalidOperationException("Authentication settings were modified concurrently. Refresh and try again.")
{
    public const string ErrorKind = "AuthenticationSettingsConcurrentChange";
}
