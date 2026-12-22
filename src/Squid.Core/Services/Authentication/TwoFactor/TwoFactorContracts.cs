using System.Security.Claims;
using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Commands.Account;
using Squid.Message.Commands.Authentication;
using Squid.Message.Models.Account;
using Squid.Message.Requests.Account;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed record TwoFactorEnrollmentMaterial(string RawSecret, string ManualEntryKey, string OtpAuthUri);

public sealed record TwoFactorVerificationResult(bool IsValid, long? MatchedTimestep, bool IsReplay)
{
    public static TwoFactorVerificationResult Invalid { get; } = new(false, null, false);
    public static TwoFactorVerificationResult Replayed(long timestep) => new(false, timestep, true);
    public static TwoFactorVerificationResult Matched(long timestep) => new(true, timestep, false);
}

public sealed record IssuedMfaChallenge(Guid ChallengeId, string RawToken, DateTimeOffset ExpiresAtUtc);

public sealed record TwoFactorPolicySnapshot(bool RequireTwoFactor, long PolicyVersion, DateTimeOffset? EnforcedAt)
{
    public static TwoFactorPolicySnapshot Default { get; } = new(false, 0, null);
}

/// <summary>
/// Proof object representing a completed second-factor verification. Only produced after
/// atomic factor verification so JWT issuance cannot accidentally stamp MFA claims.
/// </summary>
public sealed record VerifiedMfaSession(string FactorType, DateTimeOffset AuthenticatedAtUtc, long PolicyVersion);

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
    ITwoFactorFactorProvider GetRequired(string factorType);

    IReadOnlyCollection<string> SupportedFactorTypes { get; }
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

    Task<bool> TryReserveAttemptAsync(Guid challengeId, string expectedPurpose, CancellationToken ct = default);

    Task<bool> TryConsumeAsync(Guid challengeId, string expectedPurpose, CancellationToken ct = default);

    Task<int> RecordFailureAsync(Guid challengeId, CancellationToken ct = default);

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

    Task RecordFailureAsync(string accountSubject, string clientIp, CancellationToken ct = default);

    Task ResetAccountAsync(string accountSubject, CancellationToken ct = default);

    Task<int> PurgeExpiredAsync(CancellationToken ct = default);
}

public interface IMfaClientIpResolver : IScopedDependency
{
    string ResolveClientIp();
}

public interface IAuthenticationSettingsService : IScopedDependency
{
    Task<TwoFactorPolicySnapshot> GetPolicySnapshotAsync(CancellationToken ct = default);

    Task<AuthenticationSettingsDto> GetAsync(int callerUserId, CancellationToken ct = default);

    Task<AuthenticationSettingsDto> UpdateAsync(int callerUserId, UpdateAuthenticationSettingsCommand command, CancellationToken ct = default);
}

public interface IMfaService : IScopedDependency
{
    Task<LoginResponseData> EvaluatePostPasswordLoginAsync(UserAccount user, CancellationToken ct = default);

    Task<LoginResponseData> CompletePasswordChangeChallengeAsync(CompletePasswordChangeChallengeCommand command, CancellationToken ct = default);

    Task<MfaEnrollmentSetupDto> StartEnrollmentAsync(StartMfaEnrollmentCommand command, CancellationToken ct = default);

    Task<MfaEnrollmentConfirmData> ConfirmEnrollmentAsync(ConfirmMfaEnrollmentCommand command, CancellationToken ct = default);

    Task<LoginResponseData> VerifyLoginChallengeAsync(VerifyMfaChallengeCommand command, CancellationToken ct = default);

    Task<MfaStatusDto> GetMyStatusAsync(int userId, CancellationToken ct = default);

    Task<MfaEnrollmentSetupDto> StartSelfEnrollmentAsync(int userId, string factorType, CancellationToken ct = default);

    Task<MfaEnrollmentConfirmData> ConfirmSelfEnrollmentAsync(int userId, ConfirmSelfMfaEnrollmentCommand command, CancellationToken ct = default);

    Task DisableSelfAsync(int userId, DisableSelfMfaCommand command, CancellationToken ct = default);

    Task<RotateRecoveryCodesData> RotateRecoveryCodesAsync(int userId, RotateMfaRecoveryCodesCommand command, CancellationToken ct = default);

    Task ResetUserMfaAsync(int operatorUserId, ResetUserMfaCommand command, CancellationToken ct = default);

    Task VerifyActiveFactorForSensitiveActionAsync(int userId, string code, CancellationToken ct = default);

    Task<int> PurgeExpiredRecordsAsync(CancellationToken ct = default);
}

public interface IJwtSessionValidator : IScopedDependency
{
    Task<JwtSessionValidationResult> ValidateAsync(ClaimsPrincipal principal, CancellationToken ct = default);
}
