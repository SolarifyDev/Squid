using System.Security.Claims;
using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Commands.Account;
using Squid.Message.Commands.Authentication;
using Squid.Message.Models.Account;
using Squid.Message.Requests.Account;

namespace Squid.Core.Services.Authentication.TwoFactor;

internal static class MfaChallengePurposes
{
    public const string PasswordChange = "password_change";
    public const string Enrollment = "enrollment";
    public const string LoginVerify = "login_verify";
}

internal static class MfaRateLimitScopes
{
    public const string Account = "account";
    public const string Ip = "ip";
    public const string AnonymousIp = "anonymous_ip";
}

public sealed record MfaAccountBlockState(DateTimeOffset BlockedUntil, int ConsecutiveBlocks);

public sealed record TwoFactorEnrollmentMaterial(string RawSecret, string ManualEntryKey, string OtpAuthUri)
{
    public override string ToString() => $"{nameof(TwoFactorEnrollmentMaterial)} {{ [REDACTED] }}";
}

public sealed record TwoFactorVerificationResult(bool IsValid, long? MatchedTimestep = null)
{
    public static TwoFactorVerificationResult Invalid { get; } = new(false);
    public static TwoFactorVerificationResult Matched(long? timestep = null) => new(true, timestep);
}

public sealed record IssuedMfaChallenge(Guid ChallengeId, string RawToken, DateTimeOffset ExpiresAtUtc)
{
    public override string ToString() => $"{nameof(IssuedMfaChallenge)} {{ ChallengeId = {ChallengeId}, ExpiresAtUtc = {ExpiresAtUtc:O}, RawToken = [REDACTED] }}";
}

/// <summary>
/// Proof object representing a completed second-factor verification. Only produced after
/// atomic factor verification so JWT issuance cannot accidentally stamp MFA claims.
/// </summary>
public sealed record VerifiedMfaSession(string FactorType, DateTimeOffset AuthenticatedAtUtc);

public sealed record JwtSessionValidationResult(bool IsValid, string ErrorKind = null, string Message = null)
{
    public static JwtSessionValidationResult Valid { get; } = new(true);
    public static JwtSessionValidationResult Failed(string errorKind, string message) => new(false, errorKind, message);
}

/// <summary>
/// Provider-neutral contract for a second-factor method (v1: RFC 6238 TOTP).
/// </summary>
public interface ITwoFactorFactorProvider : ISingletonDependency
{
    string FactorType { get; }

    TwoFactorEnrollmentMaterial CreateEnrollment(string issuer, string accountName);

    TwoFactorEnrollmentMaterial BuildEnrollmentFromSecret(string rawSecret, string issuer, string accountName);

    TwoFactorVerificationResult Verify(string rawSecret, string code, DateTimeOffset utcNow, long? lastAcceptedTimestep);
}

public interface ITwoFactorFactorProviderRegistry : ISingletonDependency
{
    IReadOnlyList<string> SupportedFactorTypes { get; }

    string DefaultFactorType { get; }

    ITwoFactorFactorProvider GetRequired(string factorType);
}

public interface IMfaSecretProtector : IScopedDependency
{
    bool IsMasterKeyReady();

    void EnsureMasterKeyReady();

    string Protect(string rawSecret, int userId);

    string Unprotect(string ciphertext, int userId);
}

public interface IMfaChallengeStore : IScopedDependency
{
    Task<IssuedMfaChallenge> CreateAsync(int userId, string purpose, CancellationToken ct = default);

    Task<MfaAuthChallenge> ValidateActiveAsync(string rawToken, string expectedPurpose, CancellationToken ct = default);

    Task<MfaAuthChallenge> GetByIdAsync(Guid challengeId, CancellationToken ct = default);

    Task<bool> TryReserveAttemptAsync(Guid challengeId, string expectedPurpose, CancellationToken ct = default);

    Task<bool> TryConsumeAsync(Guid challengeId, string expectedPurpose, CancellationToken ct = default);

    Task RevokeUserChallengesAsync(int userId, CancellationToken ct = default);

    Task<int> PurgeExpiredAsync(CancellationToken ct = default);
}

public interface IMfaRecoveryCodeStore : IScopedDependency
{
    Task<List<string>> GenerateAndReplaceAsync(int userId, CancellationToken ct = default);

    Task<bool> TryConsumeAsync(int userId, string rawCode, CancellationToken ct = default);

    Task<int> CountUnusedAsync(int userId, CancellationToken ct = default);

    Task RevokeAllAsync(int userId, CancellationToken ct = default);
}

public interface IMfaRateLimiter : IScopedDependency
{
    Task EnsureAllowedAsync(string accountSubject, string clientIp, CancellationToken ct = default);

    /// <summary>
    /// Checks the isolated anonymous-challenge IP rate-limit bucket so unauthenticated invalid-token
    /// floods cannot block password-verified sign-ins or authenticated MFA operations behind a shared proxy.
    /// </summary>
    Task EnsureAnonymousIpAllowedAsync(string clientIp, CancellationToken ct = default);

    Task RecordAnonymousIpFailureAsync(string clientIp, CancellationToken ct = default);

    /// <summary>
    /// Returns active lockout details for the given account bucket if it is currently blocked, or <c>null</c> otherwise.
    /// </summary>
    Task<MfaAccountBlockState> GetAccountBlockStateAsync(string accountSubject, CancellationToken ct = default);

    /// <summary>
    /// Atomically reserves a verification attempt slot for the given account and/or client IP before
    /// secret decryption or code verification, eliminating concurrent burst bypasses.
    /// </summary>
    Task AcquireAttemptAsync(string accountSubject, string clientIp, CancellationToken ct = default);

    /// <summary>
    /// Refunds one previously acquired attempt slot without wiping earlier failed attempts.
    /// </summary>
    Task RefundAttemptAsync(string accountSubject, string clientIp, CancellationToken ct = default);

    /// <summary>
    /// Clears the account failure bucket and refunds the IP slot after a verification succeeds.
    /// </summary>
    Task ReleaseSuccessAsync(string accountSubject, string clientIp, CancellationToken ct = default);

    Task RecordFailureAsync(string accountSubject, string clientIp, CancellationToken ct = default);

    Task ResetAccountAsync(string accountSubject, CancellationToken ct = default);

    Task<int> PurgeExpiredAsync(CancellationToken ct = default);
}

public interface IMfaRateLimitKeyProvider : ISingletonDependency
{
    byte[] GetKey();
}

public interface IMfaClientIpResolver : ISingletonDependency
{
    string ResolveClientIp();
}

public interface IAuthenticationSettingsService : IScopedDependency
{
    Task<AuthenticationSettingsDto> GetAsync(int callerUserId, CancellationToken ct = default);

    Task<AuthenticationSettingsDto> UpdateAsync(int callerUserId, UpdateAuthenticationSettingsCommand command, CancellationToken ct = default);
}

public interface IMfaFactorVerificationService : IScopedDependency
{
    Task ExecuteWithVerifiedActiveFactorAsync(
        int userId,
        string code,
        Func<CancellationToken, Task> action,
        CancellationToken ct = default);

    Task ExecuteWithVerifiedActiveFactorAsync(
        int userId,
        string code,
        IReadOnlyCollection<int> additionalLockUserIds,
        Func<CancellationToken, Task> action,
        CancellationToken ct = default);

    Task<T> ExecuteWithVerifiedActiveFactorAsync<T>(
        int userId,
        string code,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default);

    Task<T> ExecuteWithVerifiedActiveFactorAsync<T>(
        int userId,
        string code,
        IReadOnlyCollection<int> additionalLockUserIds,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default);
}

public interface IMfaLoginChallengeService : IScopedDependency
{
    Task<LoginResponseData> EvaluatePostPasswordLoginAsync(UserAccount user, CancellationToken ct = default);

    Task<LoginResponseData> CompletePasswordChangeChallengeAsync(CompletePasswordChangeChallengeCommand command, CancellationToken ct = default);

    Task<LoginResponseData> VerifyLoginChallengeAsync(VerifyMfaChallengeCommand command, CancellationToken ct = default);
}

public interface IMfaEnrollmentService : IScopedDependency
{
    Task<MfaEnrollmentSetupDto> StartEnrollmentAsync(StartMfaEnrollmentCommand command, CancellationToken ct = default);

    Task<MfaEnrollmentConfirmData> ConfirmEnrollmentAsync(ConfirmMfaEnrollmentCommand command, CancellationToken ct = default);

    Task<MfaEnrollmentSetupDto> StartSelfEnrollmentAsync(int userId, StartSelfMfaEnrollmentCommand command, CancellationToken ct = default);

    Task<MfaEnrollmentConfirmData> ConfirmSelfEnrollmentAsync(int userId, ConfirmSelfMfaEnrollmentCommand command, CancellationToken ct = default);
}

public interface IMfaAccountManagementService : IScopedDependency
{
    Task<MfaStatusDto> GetMyStatusAsync(int userId, CancellationToken ct = default);

    Task DisableSelfAsync(int userId, DisableSelfMfaCommand command, CancellationToken ct = default);

    Task<RotateRecoveryCodesData> RotateRecoveryCodesAsync(int userId, RotateMfaRecoveryCodesCommand command, CancellationToken ct = default);

    Task ResetUserMfaAsync(int operatorUserId, ResetUserMfaCommand command, CancellationToken ct = default);

    Task<int> PurgeExpiredRecordsAsync(CancellationToken ct = default);
}

public interface IJwtSessionValidator : IScopedDependency
{
    Task<JwtSessionValidationResult> ValidateAsync(ClaimsPrincipal principal, CancellationToken ct = default);
}
