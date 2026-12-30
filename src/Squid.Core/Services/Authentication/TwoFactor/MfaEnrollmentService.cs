using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Settings.Authentication;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Account;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class MfaEnrollmentService(
    IRepository repository,
    IUnitOfWork unitOfWork,
    IUserTokenService userTokenService,
    ITwoFactorFactorProviderRegistry providerRegistry,
    IMfaSecretProtector secretProtector,
    IMfaChallengeStore challengeStore,
    IMfaRecoveryCodeStore recoveryCodeStore,
    IMfaRateLimiter rateLimiter,
    IMfaClientIpResolver clientIpResolver,
    IEventService eventService,
    TwoFactorAuthenticationSetting setting,
    TimeProvider time = null,
    IHttpContextAccessor httpContextAccessor = null) : IMfaEnrollmentService
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly PasswordHasher<UserAccount> _passwordHasher = new();

    public async Task<MfaEnrollmentSetupDto> StartEnrollmentAsync(StartMfaEnrollmentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var clientIp = clientIpResolver.ResolveClientIp();

        var challenge = await MfaServiceSupport.ValidateActiveChallengeOrRecordIpFailureAsync(
            challengeStore, rateLimiter, command.ChallengeToken, MfaChallengePurposes.Enrollment, clientIp, ct).ConfigureAwait(false);
        await rateLimiter.EnsureAllowedAsync(MfaServiceSupport.AccountSubject(challenge.UserAccountId), null, ct).ConfigureAwait(false);

        secretProtector.EnsureMasterKeyReady();

        var user = await MfaServiceSupport.LoadInteractiveUserForChallengeAsync(
            repository, challenge.UserAccountId, allowMustChangePassword: false, ct).ConfigureAwait(false);

        return await StartEnrollmentForUserAsync(user, command.FactorType, ChallengeEnrollmentScope(challenge.Id), isChallengeFlow: true, ct).ConfigureAwait(false);
    }

    public async Task<MfaEnrollmentConfirmData> ConfirmEnrollmentAsync(ConfirmMfaEnrollmentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var clientIp = clientIpResolver.ResolveClientIp();

        var challenge = await MfaServiceSupport.ValidateActiveChallengeOrRecordIpFailureAsync(
            challengeStore, rateLimiter, command.ChallengeToken, MfaChallengePurposes.Enrollment, clientIp, ct).ConfigureAwait(false);
        var accountSubject = MfaServiceSupport.AccountSubject(challenge.UserAccountId);

        await rateLimiter.EnsureAllowedAsync(accountSubject, null, ct).ConfigureAwait(false);

        secretProtector.EnsureMasterKeyReady();

        var user = await MfaServiceSupport.LoadInteractiveUserForChallengeAsync(
            repository, challenge.UserAccountId, allowMustChangePassword: false, ct).ConfigureAwait(false);
        var enrollmentScope = ChallengeEnrollmentScope(challenge.Id);
        var mfa = await MfaServiceSupport.ReadUserMfaNoTrackingAsync(repository, user.Id, ct).ConfigureAwait(false);

        if (mfa?.EnabledAt != null)
            throw new MfaAlreadyEnrolledException();

        if (mfa == null
            || string.IsNullOrWhiteSpace(mfa.PendingSecretCiphertext)
            || !string.Equals(mfa.PendingEnrollmentScope, enrollmentScope, StringComparison.Ordinal))
        {
            throw new MfaChallengeInvalidException();
        }

        var now = _time.GetUtcNow();
        if (mfa.UpdatedAt <= MfaServiceSupport.PendingEnrollmentCutoff(setting, now))
            throw new MfaChallengeExpiredException();

        // Acquire the rate-limit slot before consuming a per-challenge attempt so 429 bursts never burn challenge guesses.
        await rateLimiter.AcquireAttemptAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        try
        {
            var reserved = await challengeStore.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.Enrollment, ct).ConfigureAwait(false);

            if (!reserved)
                await MfaServiceSupport.ThrowReservationFailureAsync(challengeStore, challenge.Id, MfaChallengePurposes.Enrollment, now, ct).ConfigureAwait(false);

            var expectedPendingCiphertext = mfa.PendingSecretCiphertext;
            var rawSecret = secretProtector.Unprotect(expectedPendingCiphertext, user.Id);
            var provider = providerRegistry.GetRequired(mfa.FactorType);
            var result = MfaServiceSupport.VerifyCode(provider, rawSecret, command.Code, now, lastAcceptedTimestep: null);

            if (!result.IsValid)
                throw new MfaVerificationFailedException();

            return await ActivateEnrollmentAndIssueSessionAsync(
                user,
                mfa.FactorType,
                expectedPendingCiphertext,
                enrollmentScope,
                result.MatchedTimestep,
                now,
                accountSubject,
                clientIp,
                challengeId: challenge.Id,
                ct).ConfigureAwait(false);
        }
        catch (MfaVerificationFailedException)
        {
            await MfaServiceSupport.TryAuditAccountLockoutAsync(rateLimiter, eventService, unitOfWork, user.Id, user.UserName, preferRequestActor: true).ConfigureAwait(false);
            throw;
        }
        catch (Exception)
        {
            await MfaServiceSupport.TryRefundAttemptOnNonVerificationErrorAsync(rateLimiter, accountSubject, clientIp).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<MfaEnrollmentSetupDto> StartSelfEnrollmentAsync(int userId, StartSelfMfaEnrollmentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        secretProtector.EnsureMasterKeyReady();

        var user = await MfaServiceSupport.LoadInteractiveUserForSelfAsync(repository, userId, ct).ConfigureAwait(false);

        await MfaServiceSupport.VerifyCurrentPasswordAsync(
            _passwordHasher, user, command.CurrentPassword, rateLimiter, clientIpResolver, eventService, unitOfWork, ct).ConfigureAwait(false);

        return await StartEnrollmentForUserAsync(user, command.FactorType, ResolveSelfEnrollmentScope(user), isChallengeFlow: false, ct).ConfigureAwait(false);
    }

    public async Task<MfaEnrollmentConfirmData> ConfirmSelfEnrollmentAsync(int userId, ConfirmSelfMfaEnrollmentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        secretProtector.EnsureMasterKeyReady();

        var accountSubject = MfaServiceSupport.AccountSubject(userId);
        var clientIp = clientIpResolver.ResolveClientIp();

        await rateLimiter.EnsureAllowedAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        var user = await MfaServiceSupport.LoadInteractiveUserForSelfAsync(repository, userId, ct).ConfigureAwait(false);
        var enrollmentScope = ResolveSelfEnrollmentScope(user);
        var mfa = await MfaServiceSupport.ReadUserMfaNoTrackingAsync(repository, user.Id, ct).ConfigureAwait(false);

        if (mfa?.EnabledAt != null)
            throw new MfaAlreadyEnrolledException();

        if (mfa == null
            || string.IsNullOrWhiteSpace(mfa.PendingSecretCiphertext)
            || !string.Equals(mfa.PendingEnrollmentScope, enrollmentScope, StringComparison.Ordinal))
        {
            throw new MfaChallengeInvalidException("Two-factor enrollment has not been started. Please start enrollment again.");
        }

        var now = _time.GetUtcNow();
        if (mfa.UpdatedAt <= MfaServiceSupport.PendingEnrollmentCutoff(setting, now))
            throw new MfaChallengeExpiredException("Two-factor enrollment has expired. Please start enrollment again.");

        await rateLimiter.AcquireAttemptAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        try
        {
            var expectedPendingCiphertext = mfa.PendingSecretCiphertext;
            var rawSecret = secretProtector.Unprotect(expectedPendingCiphertext, user.Id);
            var provider = providerRegistry.GetRequired(mfa.FactorType);
            var result = MfaServiceSupport.VerifyCode(provider, rawSecret, command.Code, now, lastAcceptedTimestep: null);

            if (!result.IsValid)
                throw new MfaVerificationFailedException();

            return await ActivateEnrollmentAndIssueSessionAsync(
                user,
                mfa.FactorType,
                expectedPendingCiphertext,
                enrollmentScope,
                result.MatchedTimestep,
                now,
                accountSubject,
                clientIp,
                challengeId: null,
                ct).ConfigureAwait(false);
        }
        catch (MfaVerificationFailedException)
        {
            await MfaServiceSupport.TryAuditAccountLockoutAsync(rateLimiter, eventService, unitOfWork, user.Id, user.UserName).ConfigureAwait(false);
            throw;
        }
        catch (Exception)
        {
            await MfaServiceSupport.TryRefundAttemptOnNonVerificationErrorAsync(rateLimiter, accountSubject, clientIp).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<MfaEnrollmentSetupDto> StartEnrollmentForUserAsync(UserAccount user, string factorType, string enrollmentScope, bool isChallengeFlow, CancellationToken ct)
    {
        var provider = providerRegistry.GetRequired(factorType);
        var existing = await MfaServiceSupport.ReadUserMfaNoTrackingAsync(repository, user.Id, ct).ConfigureAwait(false);

        if (existing?.EnabledAt != null)
            throw new MfaAlreadyEnrolledException();

        var now = _time.GetUtcNow();
        var pendingReuseCutoff = MfaServiceSupport.PendingEnrollmentReuseCutoff(setting, now);
        var effectiveFactorType = provider.FactorType;
        TwoFactorEnrollmentMaterial material = null;

        // Only reuse an unconfirmed secret when the exact same challenge or JWT session retries.
        // A new sign-in or different session must always generate a fresh secret so an attacker
        // who previously started enrollment with a leaked password cannot share the victim's secret.
        if (existing != null
            && !string.IsNullOrWhiteSpace(existing.PendingSecretCiphertext)
            && string.Equals(existing.PendingEnrollmentScope, enrollmentScope, StringComparison.Ordinal)
            && string.Equals(existing.FactorType, provider.FactorType, StringComparison.OrdinalIgnoreCase)
            && existing.UpdatedAt > pendingReuseCutoff)
        {
            try
            {
                var rawSecret = secretProtector.Unprotect(existing.PendingSecretCiphertext, user.Id);
                var refreshed = await repository.ExecuteUpdateAsync<UserAccountMfa>(
                    m => m.UserAccountId == user.Id
                        && m.EnabledAt == null
                        && m.PendingSecretCiphertext == existing.PendingSecretCiphertext
                        && m.PendingEnrollmentScope == enrollmentScope,
                    s => s.SetProperty(m => m.UpdatedAt, now),
                    ct).ConfigureAwait(false);

                if (refreshed == 1)
                    material = provider.BuildEnrollmentFromSecret(rawSecret, setting.Issuer, user.UserName);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidOperationException && ex is not MfaMasterKeyRequiredException)
            {
                Log.Warning(ex, "Stored pending MFA secret for user {UserId} could not be decrypted; regenerating a fresh pending enrollment secret.", user.Id);
            }
        }

        if (material == null)
        {
            material = provider.CreateEnrollment(setting.Issuer, user.UserName);
            var protectedSecret = secretProtector.Protect(material.RawSecret, user.Id);

            if (existing == null)
            {
                (effectiveFactorType, material) = await InsertPendingEnrollmentAsync(
                    user, provider.FactorType, protectedSecret, enrollmentScope, material, now, isChallengeFlow, ct).ConfigureAwait(false);
            }
            else
            {
                var previousPending = existing.PendingSecretCiphertext;
                var previousScope = existing.PendingEnrollmentScope;
                var updated = await repository.ExecuteUpdateAsync<UserAccountMfa>(
                    m => m.UserAccountId == user.Id
                        && m.EnabledAt == null
                        && m.PendingSecretCiphertext == previousPending
                        && m.PendingEnrollmentScope == previousScope,
                    s => s.SetProperty(m => m.FactorType, provider.FactorType)
                        .SetProperty(m => m.PendingSecretCiphertext, protectedSecret)
                        .SetProperty(m => m.PendingEnrollmentScope, enrollmentScope)
                        .SetProperty(m => m.UpdatedAt, now),
                    ct).ConfigureAwait(false);

                if (updated != 1)
                {
                    var winner = await MfaServiceSupport.ReadUserMfaNoTrackingAsync(repository, user.Id, ct).ConfigureAwait(false);
                    if (winner == null)
                    {
                        // Background cleanup deleted the expired pending row concurrently; insert a fresh row cleanly.
                        (effectiveFactorType, material) = await InsertPendingEnrollmentAsync(
                            user, provider.FactorType, protectedSecret, enrollmentScope, material, now, isChallengeFlow, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        (effectiveFactorType, material) = ResolveWinningPendingEnrollment(winner, user, enrollmentScope, isChallengeFlow);
                    }
                }
            }
        }

        return new MfaEnrollmentSetupDto
        {
            FactorType = effectiveFactorType,
            ManualEntryKey = material.ManualEntryKey,
            OtpAuthUri = material.OtpAuthUri,
            Issuer = setting.Issuer,
            AccountName = user.UserName
        };
    }

    private async Task<(string FactorType, TwoFactorEnrollmentMaterial Material)> InsertPendingEnrollmentAsync(
        UserAccount user,
        string factorType,
        string protectedSecret,
        string enrollmentScope,
        TwoFactorEnrollmentMaterial material,
        DateTimeOffset now,
        bool isChallengeFlow,
        CancellationToken ct)
    {
        var created = new UserAccountMfa
        {
            UserAccountId = user.Id,
            FactorType = factorType,
            PendingSecretCiphertext = protectedSecret,
            PendingEnrollmentScope = enrollmentScope,
            UpdatedAt = now
        };

        try
        {
            await repository.InsertAsync(created, ct).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
            return (factorType, material);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            repository.Detach(created);
            var winner = await MfaServiceSupport.ReadUserMfaNoTrackingAsync(repository, user.Id, ct).ConfigureAwait(false);
            return ResolveWinningPendingEnrollment(winner, user, enrollmentScope, isChallengeFlow);
        }
    }

    private (string FactorType, TwoFactorEnrollmentMaterial Material) ResolveWinningPendingEnrollment(
        UserAccountMfa winner,
        UserAccount user,
        string expectedEnrollmentScope,
        bool isChallengeFlow)
    {
        if (winner?.EnabledAt != null)
            throw new MfaAlreadyEnrolledException();

        if (winner == null
            || string.IsNullOrWhiteSpace(winner.PendingSecretCiphertext)
            || !string.Equals(winner.PendingEnrollmentScope, expectedEnrollmentScope, StringComparison.Ordinal))
        {
            throw isChallengeFlow
                ? new MfaChallengeInvalidException()
                : new MfaChallengeInvalidException("Two-factor enrollment state changed. Please start enrollment again.");
        }

        var winnerProvider = providerRegistry.GetRequired(winner.FactorType);
        var rawSecret = secretProtector.Unprotect(winner.PendingSecretCiphertext, user.Id);
        return (winnerProvider.FactorType, winnerProvider.BuildEnrollmentFromSecret(rawSecret, setting.Issuer, user.UserName));
    }

    private static string ChallengeEnrollmentScope(Guid challengeId) => $"challenge:{challengeId:N}";

    private string ResolveSelfEnrollmentScope(UserAccount user)
    {
        var httpContext = httpContextAccessor?.HttpContext;
        if (httpContext != null)
        {
            var jti = httpContext.User?.FindFirst(JwtRegisteredClaimNames.Jti)?.Value;
            if (!string.IsNullOrWhiteSpace(jti))
            {
                var trimmedJti = jti.Trim();
                if (trimmedJti.Length <= 64)
                    return $"session:{trimmedJti}";

                var jtiHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(trimmedJti)));
                return $"session:sha256:{jtiHash[..32]}";
            }

            var authHeader = httpContext.Request?.Headers.Authorization.ToString();
            if (!string.IsNullOrWhiteSpace(authHeader))
            {
                var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(authHeader.Trim())));
                return $"token:{hash[..32]}";
            }
        }

        return $"self:{user.Id}:v{user.SignInVersion}";
    }

    private async Task<MfaEnrollmentConfirmData> ActivateEnrollmentAndIssueSessionAsync(
        UserAccount user,
        string factorType,
        string expectedPendingCiphertext,
        string expectedEnrollmentScope,
        long? matchedTimestep,
        DateTimeOffset now,
        string accountSubject,
        string clientIp,
        Guid? challengeId,
        CancellationToken ct)
    {
        return await MfaServiceSupport.ExecuteInTransactionAsync(repository, async () =>
        {
            await MfaServiceSupport.LockUserAccountsAsync(repository, [user.Id], ct).ConfigureAwait(false);

            if (challengeId.HasValue)
            {
                var consumed = await challengeStore.TryConsumeAsync(challengeId.Value, MfaChallengePurposes.Enrollment, ct).ConfigureAwait(false);
                if (!consumed)
                    throw new MfaChallengeInvalidException();
            }

            // Atomic compare-and-set activation: prevents concurrent double-activation or promotion of a stale pending secret.
            var activated = await repository.ExecuteUpdateAsync<UserAccountMfa>(
                m => m.UserAccountId == user.Id
                    && m.EnabledAt == null
                    && m.PendingSecretCiphertext == expectedPendingCiphertext
                    && m.PendingEnrollmentScope == expectedEnrollmentScope,
                s => s.SetProperty(m => m.SecretCiphertext, expectedPendingCiphertext)
                    .SetProperty(m => m.PendingSecretCiphertext, (string)null)
                    .SetProperty(m => m.PendingEnrollmentScope, (string)null)
                    .SetProperty(m => m.EnabledAt, now)
                    .SetProperty(m => m.LastAcceptedTimestep, matchedTimestep)
                    .SetProperty(m => m.ReenrollmentRequired, false)
                    .SetProperty(m => m.UpdatedAt, now),
                ct).ConfigureAwait(false);

            if (activated != 1)
            {
                var latest = await MfaServiceSupport.ReadUserMfaNoTrackingAsync(repository, user.Id, ct).ConfigureAwait(false);
                if (latest?.EnabledAt != null)
                    throw new MfaAlreadyEnrolledException();

                throw challengeId.HasValue
                    ? new MfaChallengeInvalidException()
                    : new MfaChallengeInvalidException("Two-factor enrollment state changed. Please start enrollment again.");
            }

            var lockedUser = challengeId.HasValue
                ? await MfaServiceSupport.LoadInteractiveUserForChallengeAsync(repository, user.Id, allowMustChangePassword: false, ct).ConfigureAwait(false)
                : await MfaServiceSupport.LoadInteractiveUserForSelfAsync(repository, user.Id, ct).ConfigureAwait(false);

            // Generate recovery codes before bumping SignInVersion so the UserAccount concurrency check
            // runs cleanly and maps conflicts to 409 UserAccountConcurrentChangeException.
            var generatedCodes = await recoveryCodeStore.GenerateAndReplaceAsync(lockedUser.Id, ct).ConfigureAwait(false);

            // Increment sign_in_version without full-row overwrite and revoke remaining challenges so any
            // pre-enrollment password-only JWTs are invalidated immediately.
            await MfaServiceSupport.BumpUserSignInVersionAsync(
                repository,
                unitOfWork,
                lockedUser,
                lockedUser.Id,
                now.UtcDateTime,
                ct,
                requireActiveInteractiveAccount: true,
                expectedSignInVersion: user.SignInVersion).ConfigureAwait(false);
            await challengeStore.RevokeUserChallengesAsync(lockedUser.Id, ct).ConfigureAwait(false);

            await eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserTwoFactorEnrolled,
                SpaceId = 0,
                DocumentId = lockedUser.Id,
                ActorUserId = lockedUser.Id,
                ActorUsername = lockedUser.UserName,
                PreferRequestActor = challengeId.HasValue,
                References = new DocumentEventReferences
                {
                    DocumentType = nameof(UserAccount),
                    Name = lockedUser.UserName,
                    DocumentId = lockedUser.Id
                }
            }, ct).ConfigureAwait(false);

            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

            // Only the hashes are stored. Prepare the complete response before committing the new codes.
            await rateLimiter.ReleaseSuccessAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

            var token = userTokenService.GenerateMfaToken(lockedUser, new VerifiedMfaSession(factorType, now));

            return new MfaEnrollmentConfirmData
            {
                Stage = LoginStages.Authenticated,
                FactorType = factorType,
                AccessToken = token.AccessToken,
                ExpiresAtUtc = token.ExpiresAtUtc,
                UserAccount = MfaServiceSupport.ToDto(lockedUser, twoFactorEnabled: true),
                RecoveryCodes = generatedCodes
            };
        }, ct).ConfigureAwait(false);
    }
}
