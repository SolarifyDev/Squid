using Microsoft.AspNetCore.Identity;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Events;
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

    public async Task<LoginResponseData> EvaluatePostPasswordLoginAsync(UserAccount user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        var mfa = await MfaServiceSupport.ReadUserMfaNoTrackingAsync(repository, user.Id, ct).ConfigureAwait(false);
        var settings = await MfaServiceSupport.ReadAuthenticationSettingsAsync(repository, ct).ConfigureAwait(false);
        var mfaApplies = mfa?.EnabledAt != null || settings?.RequireTwoFactor == true;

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
                    UserAccount = MfaServiceSupport.ToDto(user),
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
                UserAccount = MfaServiceSupport.ToDto(user),
                MustChangePassword = false
            };
        }

        if (settings?.RequireTwoFactor == true)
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

        var clientIp = clientIpResolver.ResolveClientIp();
        await rateLimiter.EnsureAllowedAsync(null, clientIp, ct).ConfigureAwait(false);

        var challenge = await MfaServiceSupport.ValidateActiveChallengeOrRecordIpFailureAsync(
            challengeStore, rateLimiter, command.ChallengeToken, MfaChallengePurposes.PasswordChange, clientIp, ct).ConfigureAwait(false);
        var user = await MfaServiceSupport.LoadInteractiveUserForChallengeAsync(
            repository, challenge.UserAccountId, allowMustChangePassword: true, ct).ConfigureAwait(false);

        if (!user.MustChangePassword)
            throw new MfaChallengeInvalidException();

        var now = _time.GetUtcNow();

        await MfaServiceSupport.ExecuteInTransactionAsync(repository, async () =>
        {
            var consumed = await challengeStore.TryConsumeAsync(challenge.Id, MfaChallengePurposes.PasswordChange, ct).ConfigureAwait(false);

            if (!consumed)
                throw new MfaChallengeInvalidException();

            // Revoke any other in-flight challenges (including concurrent password_change challenges) so they cannot overwrite the new password.
            await challengeStore.RevokeUserChallengesAsync(user.Id, ct).ConfigureAwait(false);

            user.PasswordHash = _passwordHasher.HashPassword(user, command.NewPassword);
            user.MustChangePassword = false;
            user.SignInVersion++;
            user.LastModifiedDate = now;

            await repository.UpdateAsync(user, ct).ConfigureAwait(false);
            await MfaServiceSupport.SaveChangesHandlingUserConcurrencyAsync(repository, unitOfWork, user.Id, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return await EvaluatePostPasswordLoginAsync(user, ct).ConfigureAwait(false);
    }

    public async Task<LoginResponseData> VerifyLoginChallengeAsync(VerifyMfaChallengeCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var clientIp = clientIpResolver.ResolveClientIp();
        await rateLimiter.EnsureAllowedAsync(null, clientIp, ct).ConfigureAwait(false);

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

        var reserved = await challengeStore.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

        if (!reserved)
            await MfaServiceSupport.ThrowReservationFailureAsync(challengeStore, challenge.Id, MfaChallengePurposes.LoginVerify, _time.GetUtcNow(), ct).ConfigureAwait(false);

        if (hasCode)
            return await VerifyLoginFactorCodeAsync(user, mfa, challenge, command.Code, accountSubject, clientIp, ct).ConfigureAwait(false);

        return await VerifyLoginRecoveryCodeAsync(user, challenge, command.RecoveryCode, accountSubject, clientIp, ct).ConfigureAwait(false);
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
        {
            await rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new MfaVerificationFailedException();
        }

        var succeeded = await MfaServiceSupport.ExecuteInTransactionAsync(repository, async () =>
        {
            if (result.MatchedTimestep.HasValue)
            {
                var matchedTimestep = result.MatchedTimestep.Value;

                var updated = await repository.ExecuteUpdateAsync<UserAccountMfa>(
                    m => m.UserAccountId == user.Id
                        && m.EnabledAt != null
                        && (m.LastAcceptedTimestep == null || m.LastAcceptedTimestep < matchedTimestep),
                    s => s.SetProperty(m => m.LastAcceptedTimestep, matchedTimestep).SetProperty(m => m.UpdatedAt, now),
                    ct).ConfigureAwait(false);

                if (updated != 1)
                    return false;
            }

            var consumed = await challengeStore.TryConsumeAsync(challenge.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

            if (!consumed)
                throw new MfaChallengeInvalidException();

            return true;
        }, ct).ConfigureAwait(false);

        if (!succeeded)
        {
            await rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new MfaVerificationFailedException();
        }

        await rateLimiter.ResetAccountAsync(accountSubject, ct).ConfigureAwait(false);

        var token = userTokenService.GenerateMfaToken(user, new VerifiedMfaSession(mfa.FactorType, now));

        return new LoginResponseData
        {
            Stage = LoginStages.Authenticated,
            AccessToken = token.AccessToken,
            ExpiresAtUtc = token.ExpiresAtUtc,
            UserAccount = MfaServiceSupport.ToDto(user),
            MustChangePassword = false
        };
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

        var result = await MfaServiceSupport.ExecuteInTransactionAsync<LoginResponseData>(repository, async () =>
        {
            var consumedCode = await recoveryCodeStore.TryConsumeAsync(user.Id, recoveryCode, ct).ConfigureAwait(false);

            if (!consumedCode)
                return null;

            var consumedChallenge = await challengeStore.TryConsumeAsync(challenge.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

            if (!consumedChallenge)
                throw new MfaChallengeInvalidException();

            var trackedMfa = await MfaServiceSupport.FindUserMfaAsync(repository, user.Id, ct).ConfigureAwait(false);
            if (trackedMfa != null)
            {
                MfaServiceSupport.ClearMfaEnrollment(trackedMfa, now);
                await repository.UpdateAsync(trackedMfa, ct).ConfigureAwait(false);
            }

            user.SignInVersion++;
            user.LastModifiedDate = now;
            await repository.UpdateAsync(user, ct).ConfigureAwait(false);

            await recoveryCodeStore.RevokeAllAsync(user.Id, ct).ConfigureAwait(false);
            await challengeStore.RevokeUserChallengesAsync(user.Id, ct).ConfigureAwait(false);

            await eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserRecoveryCodeUsed,
                SpaceId = 0,
                DocumentId = user.Id,
                ActorUserId = user.Id,
                ActorUsername = user.UserName,
                References = new { Document = user.UserName }
            }, ct).ConfigureAwait(false);

            await MfaServiceSupport.SaveChangesHandlingUserConcurrencyAsync(repository, unitOfWork, user.Id, ct).ConfigureAwait(false);

            var enrollment = await CreateEnrollmentChallengeAsync(user, ct).ConfigureAwait(false);
            await rateLimiter.ResetAccountAsync(accountSubject, ct).ConfigureAwait(false);

            return enrollment;
        }, ct).ConfigureAwait(false);

        if (result != null)
            return result;

        await rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
        throw new MfaVerificationFailedException();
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
