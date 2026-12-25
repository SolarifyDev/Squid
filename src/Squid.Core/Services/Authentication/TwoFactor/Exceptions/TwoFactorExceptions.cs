using Squid.Message.Constants;

namespace Squid.Core.Services.Authentication.TwoFactor.Exceptions;

public sealed class MfaChallengeInvalidException(string message = "The authentication challenge is invalid or has already been used.")
    : UnauthorizedAccessException(message)
{
    public const string ErrorKind = TwoFactorErrorKinds.MfaChallengeInvalid;
}

public sealed class MfaChallengeExpiredException(string message = "The authentication challenge has expired. Please sign in again.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = TwoFactorErrorKinds.MfaChallengeExpired;
}

public sealed class MfaChallengeLockedException(string message = "Too many failed verification attempts for this challenge. Please sign in again.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = TwoFactorErrorKinds.MfaChallengeLocked;
}

public sealed class MfaVerificationFailedException(string message = "The verification code is invalid.")
    : UnauthorizedAccessException(message)
{
    public const string ErrorKind = TwoFactorErrorKinds.MfaVerificationFailed;
}

public sealed class MfaRateLimitedException(int retryAfterSeconds = 60, string message = "Too many failed authentication attempts. Please wait before trying again.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = TwoFactorErrorKinds.MfaRateLimited;

    public int RetryAfterSeconds { get; } = Math.Max(1, retryAfterSeconds);
}

public sealed class MfaMasterKeyRequiredException(string message = "Two-factor authentication cannot be enabled because a strong at-rest encryption master key (Security:VariableEncryption:MasterKey or Security:VariableEncryption:Keys) is not configured.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = TwoFactorErrorKinds.MfaMasterKeyRequired;
}

public sealed class MfaNotEnrolledException(string message = "Two-factor authentication must be enabled on your account before performing this action.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = TwoFactorErrorKinds.MfaNotEnrolled;
}

public sealed class MfaAlreadyEnrolledException(string message = "Two-factor authentication is already enabled on this account.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = TwoFactorErrorKinds.MfaAlreadyEnrolled;
}

public sealed class MfaDisableForbiddenByPolicyException(string message = "Two-factor authentication is required by instance policy and cannot be disabled.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = TwoFactorErrorKinds.MfaDisableForbiddenByPolicy;
}

public sealed class MfaUnsupportedFactorException(string factorType)
    : ArgumentException($"Unsupported two-factor authentication method '{SanitizeFactorType(factorType)}'.")
{
    public const string ErrorKind = TwoFactorErrorKinds.MfaUnsupportedFactor;

    private static string SanitizeFactorType(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var trimmed = raw.Trim();
        var buffer = new char[Math.Min(trimmed.Length, 32)];
        var count = 0;

        foreach (var ch in trimmed)
        {
            if (count >= buffer.Length)
                break;

            if (!char.IsControl(ch))
                buffer[count++] = ch;
        }

        return new string(buffer, 0, count);
    }
}

public sealed class MfaNotSupportedForAccountException(string message = "Two-factor authentication is only available for interactive user accounts.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = TwoFactorErrorKinds.MfaNotSupportedForAccount;
}

public sealed class MfaSelfResetNotAllowedException(string message = "Administrators cannot reset their own two-factor authentication. Use the self-service flow or ask another administrator.")
    : InvalidOperationException(message)
{
    public const string ErrorKind = TwoFactorErrorKinds.MfaSelfResetNotAllowed;
}

public sealed class AuthenticationSettingsConcurrentChangeException()
    : InvalidOperationException("Authentication settings were modified concurrently. Refresh and try again.")
{
    public const string ErrorKind = TwoFactorErrorKinds.AuthenticationSettingsConcurrentChange;
}
