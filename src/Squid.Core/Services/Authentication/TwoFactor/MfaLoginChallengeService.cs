using Microsoft.AspNetCore.Identity;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Validators.Account;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Account;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class MfaLoginChallengeService(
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
    TimeProvider time = null) : IMfaLoginChallengeService
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly PasswordHasher<UserAccount> _passwordHasher = new();

    public Task<LoginResponseData> EvaluatePostPasswordLoginAsync(UserAccount user, CancellationToken ct = default)
        => EvaluatePostPasswordLoginCoreAsync(user, checkRateLimit: true, ct);

    private async Task<LoginResponseData> EvaluatePostPasswordLoginCoreAsync(UserAccount user, bool checkRateLimit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);

        var mfa = await MfaServiceSupport.ReadUserMfaNoTrackingAsync(repository, user.Id, ct).ConfigureAwait(false);
        var settings = await MfaServiceSupport.ReadAuthenticationSettingsAsync(repository, ct).ConfigureAwait(false);
        var userPolicyMode = await MfaServiceSupport.ReadUserTwoFactorPolicyModeNoTrackingAsync(repository, user.Id, ct).ConfigureAwait(false);
        var requiredByPolicy = MfaServiceSupport.IsTwoFactorRequiredForUser(settings?.RequireTwoFactor == true, userPolicyMode);
        var reenrollmentRequired = mfa?.ReenrollmentRequired == true;
        var mfaApplies = mfa?.EnabledAt != null || reenrollmentRequired || requiredByPolicy;

        if (checkRateLimit && mfaApplies)
        {
            await rateLimiter.EnsureAllowedAsync(
                MfaServiceSupport.AccountSubject(user.Id),
                clientIpResolver.ResolveClientIp(),
                ct).ConfigureAwait(false);
        }

        if (user.MustChangePassword)
        {
            if (mfaApplies)
            {
                var challenge = await challengeStore.CreateAsync(user.Id, MfaChallengePurposes.PasswordChange, ct).ConfigureAwait(false);

                return new LoginResponseData
                {
                    Stage = LoginStages.PasswordChangeRequired,
                    ChallengeToken = challenge.RawToken,
                    ChallengeExpiresAtUtc = challenge.ExpiresAtUtc,
                    UserAccount = MfaServiceSupport.ToDto(user, twoFactorEnabled: mfa?.EnabledAt != null),
                    MustChangePassword = true
                };
            }

            // When global 2FA is off and the user has no MFA factor enrolled, preserve standard password-change sign-in compatibility.
            var legacyToken = userTokenService.GenerateToken(user);

            return new LoginResponseData
            {
                Stage = LoginStages.Authenticated,
                AccessToken = legacyToken.AccessToken,
                ExpiresAtUtc = legacyToken.ExpiresAtUtc,
                UserAccount = MfaServiceSupport.ToDto(user),
                MustChangePassword = true
            };
        }

        if (mfa?.EnabledAt != null)
        {
            var challenge = await challengeStore.CreateAsync(user.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

            return new LoginResponseData
            {
                Stage = LoginStages.MfaRequired,
                FactorType = mfa.FactorType,
                ChallengeToken = challenge.RawToken,
                ChallengeExpiresAtUtc = challenge.ExpiresAtUtc,
                UserAccount = MfaServiceSupport.ToDto(user, twoFactorEnabled: true),
                MustChangePassword = false
            };
        }

        if (reenrollmentRequired || requiredByPolicy)
        {
            secretProtector.EnsureMasterKeyReady();
            return await CreateEnrollmentChallengeAsync(user, ct).ConfigureAwait(false);
        }

        var token = userTokenService.GenerateToken(user);

        return new LoginResponseData
        {
            Stage = LoginStages.Authenticated,
            AccessToken = token.AccessToken,
            ExpiresAtUtc = token.ExpiresAtUtc,
            UserAccount = MfaServiceSupport.ToDto(user),
            MustChangePassword = false
        };
    }

    public async Task<LoginResponseData> CompletePasswordChangeChallengeAsync(CompletePasswordChangeChallengeCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        const int minimumLength = PasswordPolicy.MinimumLength;
        if (string.IsNullOrWhiteSpace(command.NewPassword) || command.NewPassword.Length < minimumLength)
            throw new ArgumentException($"New password must be at least {minimumLength} characters");

        if (command.NewPassword.Length > MfaValidationLimits.MaxPasswordLength)
            throw new ArgumentException($"New password must not exceed {MfaValidationLimits.MaxPasswordLength} characters");

        var clientIp = clientIpResolver.ResolveClientIp();

        var challenge = await MfaServiceSupport.ValidateActiveChallengeOrRecordIpFailureAsync(
            challengeStore, rateLimiter, command.ChallengeToken, MfaChallengePurposes.PasswordChange, clientIp, ct).ConfigureAwait(false);
        await rateLimiter.EnsureAllowedAsync(MfaServiceSupport.AccountSubject(challenge.UserAccountId), null, ct).ConfigureAwait(false);

        var user = await MfaServiceSupport.LoadInteractiveUserForChallengeAsync(
            repository, challenge.UserAccountId, allowMustChangePassword: true, ct).ConfigureAwait(false);

        if (!user.MustChangePassword)
            throw new MfaChallengeInvalidException();

        var now = _time.GetUtcNow();
        var newPasswordHash = _passwordHasher.HashPassword(user, command.NewPassword);

        return await MfaServiceSupport.ExecuteInTransactionAsync(repository, async () =>
        {
            await MfaServiceSupport.LockUserAccountsAsync(repository, [user.Id], ct).ConfigureAwait(false);

            var consumed = await challengeStore.TryConsumeAsync(challenge.Id, MfaChallengePurposes.PasswordChange, ct).ConfigureAwait(false);

            if (!consumed)
                throw new MfaChallengeInvalidException();

            // Revoke any other in-flight challenges (including concurrent password_change challenges) so they cannot overwrite the new password.
            await challengeStore.RevokeUserChallengesAsync(user.Id, ct).ConfigureAwait(false);

            await MfaServiceSupport.CompletePasswordChangeOnUserAsync(
                repository, unitOfWork, user, newPasswordHash, now.UtcDateTime, ct).ConfigureAwait(false);

            return await EvaluatePostPasswordLoginCoreAsync(user, checkRateLimit: false, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<LoginResponseData> VerifyLoginChallengeAsync(VerifyMfaChallengeCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var clientIp = clientIpResolver.ResolveClientIp();

        var challenge = await MfaServiceSupport.ValidateActiveChallengeOrRecordIpFailureAsync(
            challengeStore, rateLimiter, command.ChallengeToken, MfaChallengePurposes.LoginVerify, clientIp, ct).ConfigureAwait(false);
        var accountSubject = MfaServiceSupport.AccountSubject(challenge.UserAccountId);

        await rateLimiter.EnsureAllowedAsync(accountSubject, null, ct).ConfigureAwait(false);

        var user = await MfaServiceSupport.LoadInteractiveUserForChallengeAsync(
            repository, challenge.UserAccountId, allowMustChangePassword: false, ct).ConfigureAwait(false);
        var mfa = await MfaServiceSupport.ReadUserMfaNoTrackingAsync(repository, user.Id, ct).ConfigureAwait(false);

        if (mfa == null || mfa.EnabledAt == null || string.IsNullOrWhiteSpace(mfa.SecretCiphertext))
            throw new MfaChallengeInvalidException();

        var hasCode = !string.IsNullOrWhiteSpace(command.Code);
        var hasRecoveryCode = !string.IsNullOrWhiteSpace(command.RecoveryCode);

        if (hasCode == hasRecoveryCode)
            throw new MfaVerificationFailedException("Provide either a verification code or a recovery code.");

        secretProtector.EnsureMasterKeyReady();

        // Acquire the rate-limit slot before consuming a per-challenge attempt so 429 bursts never burn challenge guesses.
        await rateLimiter.AcquireAttemptAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        try
        {
            var reserved = await challengeStore.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

            if (!reserved)
                await MfaServiceSupport.ThrowReservationFailureAsync(challengeStore, challenge.Id, MfaChallengePurposes.LoginVerify, _time.GetUtcNow(), ct).ConfigureAwait(false);

            if (hasCode)
                return await VerifyLoginFactorCodeAsync(user, mfa, challenge, command.Code, accountSubject, clientIp, ct).ConfigureAwait(false);

            return await VerifyLoginRecoveryCodeAsync(user, challenge, command.RecoveryCode, accountSubject, clientIp, ct).ConfigureAwait(false);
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

    private async Task<LoginResponseData> VerifyLoginFactorCodeAsync(
        UserAccount user,
        UserAccountMfa mfa,
        MfaAuthChallenge challenge,
        string code,
        string accountSubject,
        string clientIp,
        CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var rawSecret = secretProtector.Unprotect(mfa.SecretCiphertext, user.Id);
        var provider = providerRegistry.GetRequired(mfa.FactorType);
        var result = MfaServiceSupport.VerifyCode(provider, rawSecret, code, now, mfa.LastAcceptedTimestep);

        if (!result.IsValid)
            throw new MfaVerificationFailedException();

        return await MfaServiceSupport.ExecuteInTransactionAsync(repository, async () =>
        {
            await MfaServiceSupport.LockUserAccountsAsync(repository, [user.Id], ct).ConfigureAwait(false);

            var factorSnapshotMatches = await MfaServiceSupport.TryConfirmFactorSnapshotAsync(
                repository, user.Id, mfa.FactorType, mfa.SecretCiphertext, result.MatchedTimestep, now, ct).ConfigureAwait(false);

            if (!factorSnapshotMatches)
                throw new MfaVerificationFailedException();

            var consumed = await challengeStore.TryConsumeAsync(challenge.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

            if (!consumed)
                throw new MfaChallengeInvalidException();

            var lockedUser = await MfaServiceSupport.LoadInteractiveUserForChallengeAsync(
                repository, user.Id, allowMustChangePassword: false, ct).ConfigureAwait(false);

            await rateLimiter.ReleaseSuccessAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

            var token = userTokenService.GenerateMfaToken(lockedUser, new VerifiedMfaSession(mfa.FactorType, now));

            return new LoginResponseData
            {
                Stage = LoginStages.Authenticated,
                AccessToken = token.AccessToken,
                ExpiresAtUtc = token.ExpiresAtUtc,
                UserAccount = MfaServiceSupport.ToDto(lockedUser, twoFactorEnabled: true),
                MustChangePassword = false
            };
        }, ct).ConfigureAwait(false);
    }

    private async Task<LoginResponseData> VerifyLoginRecoveryCodeAsync(
        UserAccount user,
        MfaAuthChallenge challenge,
        string recoveryCode,
        string accountSubject,
        string clientIp,
        CancellationToken ct)
    {
        var now = _time.GetUtcNow();

        return await MfaServiceSupport.ExecuteInTransactionAsync(repository, async () =>
        {
            await MfaServiceSupport.LockUserAccountsAsync(repository, [user.Id], ct).ConfigureAwait(false);

            var consumedCode = await recoveryCodeStore.TryConsumeAsync(user.Id, recoveryCode, ct).ConfigureAwait(false);

            if (!consumedCode)
                throw new MfaVerificationFailedException();

            var consumedChallenge = await challengeStore.TryConsumeAsync(challenge.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

            if (!consumedChallenge)
                throw new MfaChallengeInvalidException();

            var lockedUser = await MfaServiceSupport.LoadInteractiveUserForChallengeAsync(
                repository, user.Id, allowMustChangePassword: false, ct).ConfigureAwait(false);

            var trackedMfa = await MfaServiceSupport.FindUserMfaAsync(repository, lockedUser.Id, ct).ConfigureAwait(false);
            if (trackedMfa != null)
            {
                // Keep re-enrollment mandatory even when global RequireTwoFactor is false so recovery-code login
                // cannot silently downgrade an enrolled account back to password-only authentication.
                MfaServiceSupport.ClearMfaEnrollment(trackedMfa, now, reenrollmentRequired: true);
                await repository.UpdateAsync(trackedMfa, ct).ConfigureAwait(false);
            }

            await MfaServiceSupport.BumpUserSignInVersionAsync(
                repository,
                unitOfWork,
                lockedUser,
                lockedUser.Id,
                now.UtcDateTime,
                ct,
                requireActiveInteractiveAccount: true,
                expectedSignInVersion: user.SignInVersion).ConfigureAwait(false);

            await recoveryCodeStore.RevokeAllAsync(lockedUser.Id, ct).ConfigureAwait(false);
            await challengeStore.RevokeUserChallengesAsync(lockedUser.Id, ct).ConfigureAwait(false);

            await eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserRecoveryCodeUsed,
                SpaceId = 0,
                DocumentId = lockedUser.Id,
                ActorUserId = lockedUser.Id,
                ActorUsername = lockedUser.UserName,
                PreferRequestActor = true,
                References = new DocumentEventReferences
                {
                    DocumentType = nameof(UserAccount),
                    Name = lockedUser.UserName,
                    DocumentId = lockedUser.Id
                }
            }, ct).ConfigureAwait(false);

            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

            var enrollment = await CreateEnrollmentChallengeAsync(lockedUser, ct).ConfigureAwait(false);
            await rateLimiter.ReleaseSuccessAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

            return enrollment;
        }, ct).ConfigureAwait(false);
    }

    private async Task<LoginResponseData> CreateEnrollmentChallengeAsync(UserAccount user, CancellationToken ct)
    {
        var enrollmentChallenge = await challengeStore.CreateAsync(user.Id, MfaChallengePurposes.Enrollment, ct).ConfigureAwait(false);

        return new LoginResponseData
        {
            Stage = LoginStages.EnrollmentRequired,
            ChallengeToken = enrollmentChallenge.RawToken,
            ChallengeExpiresAtUtc = enrollmentChallenge.ExpiresAtUtc,
            UserAccount = MfaServiceSupport.ToDto(user),
            MustChangePassword = false
        };
    }
}
