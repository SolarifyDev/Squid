using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Settings.Authentication;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Account;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Account;

namespace Squid.Core.Services.Authentication.TwoFactor;

public class MfaService : IMfaService
{
    private readonly IRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IUserTokenService _userTokenService;
    private readonly ITwoFactorFactorProviderRegistry _providerRegistry;
    private readonly IMfaSecretProtector _secretProtector;
    private readonly IMfaChallengeStore _challengeStore;
    private readonly IMfaRecoveryCodeStore _recoveryCodeStore;
    private readonly IMfaRateLimiter _rateLimiter;
    private readonly IMfaClientIpResolver _clientIpResolver;
    private readonly IEventService _eventService;
    private readonly TwoFactorAuthenticationSetting _setting;
    private readonly TimeProvider _time;
    private readonly PasswordHasher<UserAccount> _passwordHasher = new();

    public MfaService(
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
        TimeProvider time = null)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
        _userTokenService = userTokenService;
        _providerRegistry = providerRegistry;
        _secretProtector = secretProtector;
        _challengeStore = challengeStore;
        _recoveryCodeStore = recoveryCodeStore;
        _rateLimiter = rateLimiter;
        _clientIpResolver = clientIpResolver;
        _eventService = eventService;
        _setting = setting;
        _time = time ?? TimeProvider.System;
    }

    public async Task<LoginResponseData> EvaluatePostPasswordLoginAsync(UserAccount user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        var mfa = await ReadUserMfaNoTrackingAsync(user.Id, ct).ConfigureAwait(false);
        var settings = await ReadAuthenticationSettingsAsync(ct).ConfigureAwait(false);
        var mfaApplies = mfa?.EnabledAt != null || settings?.RequireTwoFactor == true;

        if (user.MustChangePassword)
        {
            if (mfaApplies)
            {
                var challenge = await _challengeStore.CreateAsync(user.Id, MfaChallengePurposes.PasswordChange, ct).ConfigureAwait(false);

                return new LoginResponseData
                {
                    Stage = LoginStages.PasswordChangeRequired,
                    ChallengeToken = challenge.RawToken,
                    ChallengeExpiresAtUtc = challenge.ExpiresAtUtc,
                    UserAccount = ToDto(user),
                    MustChangePassword = true
                };
            }

            // When global 2FA is off and the user has no MFA factor enrolled, preserve standard password-change sign-in compatibility.
            var legacyToken = _userTokenService.GenerateToken(user);

            return new LoginResponseData
            {
                Stage = LoginStages.Authenticated,
                AccessToken = legacyToken.AccessToken,
                ExpiresAtUtc = legacyToken.ExpiresAtUtc,
                UserAccount = ToDto(user),
                MustChangePassword = true
            };
        }

        if (mfa?.EnabledAt != null)
        {
            var challenge = await _challengeStore.CreateAsync(user.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

            return new LoginResponseData
            {
                Stage = LoginStages.MfaRequired,
                FactorType = mfa.FactorType,
                ChallengeToken = challenge.RawToken,
                ChallengeExpiresAtUtc = challenge.ExpiresAtUtc,
                UserAccount = ToDto(user),
                MustChangePassword = false
            };
        }

        if (settings?.RequireTwoFactor == true)
        {
            _secretProtector.EnsureMasterKeyReady();
            return await CreateEnrollmentChallengeAsync(user, ct).ConfigureAwait(false);
        }

        var token = _userTokenService.GenerateToken(user);

        return new LoginResponseData
        {
            Stage = LoginStages.Authenticated,
            AccessToken = token.AccessToken,
            ExpiresAtUtc = token.ExpiresAtUtc,
            UserAccount = ToDto(user),
            MustChangePassword = false
        };
    }

    public async Task<LoginResponseData> CompletePasswordChangeChallengeAsync(CompletePasswordChangeChallengeCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        const int minimumLength = PasswordPolicy.MinimumLength;
        if (string.IsNullOrWhiteSpace(command.NewPassword) || command.NewPassword.Length < minimumLength)
            throw new ArgumentException($"New password must be at least {minimumLength} characters");

        var clientIp = _clientIpResolver.ResolveClientIp();
        await _rateLimiter.EnsureAllowedAsync(null, clientIp, ct).ConfigureAwait(false);

        var challenge = await _challengeStore.ValidateActiveAsync(command.ChallengeToken, MfaChallengePurposes.PasswordChange, ct).ConfigureAwait(false);
        var user = await LoadInteractiveUserForChallengeAsync(challenge.UserAccountId, allowMustChangePassword: true, ct).ConfigureAwait(false);

        if (!user.MustChangePassword)
            throw new MfaChallengeInvalidException();

        var now = UtcNow();

        await ExecuteInTransactionAsync(async () =>
        {
            var consumed = await _challengeStore.TryConsumeAsync(challenge.Id, MfaChallengePurposes.PasswordChange, ct).ConfigureAwait(false);

            if (!consumed)
                throw new MfaChallengeInvalidException();

            // Revoke any other in-flight challenges (including concurrent password_change challenges) so they cannot overwrite the new password.
            await _challengeStore.RevokeUserChallengesAsync(user.Id, ct).ConfigureAwait(false);

            user.PasswordHash = _passwordHasher.HashPassword(user, command.NewPassword);
            user.MustChangePassword = false;
            user.SignInVersion++;
            user.LastModifiedDate = now;

            await _repository.UpdateAsync(user, ct).ConfigureAwait(false);
            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return await EvaluatePostPasswordLoginAsync(user, ct).ConfigureAwait(false);
    }

    public async Task<MfaEnrollmentSetupDto> StartEnrollmentAsync(StartMfaEnrollmentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        _secretProtector.EnsureMasterKeyReady();

        var clientIp = _clientIpResolver.ResolveClientIp();
        await _rateLimiter.EnsureAllowedAsync(null, clientIp, ct).ConfigureAwait(false);

        var challenge = await _challengeStore.ValidateActiveAsync(command.ChallengeToken, MfaChallengePurposes.Enrollment, ct).ConfigureAwait(false);
        var user = await LoadInteractiveUserForChallengeAsync(challenge.UserAccountId, allowMustChangePassword: false, ct).ConfigureAwait(false);

        return await StartEnrollmentForUserAsync(user, command.FactorType, ct).ConfigureAwait(false);
    }

    public async Task<MfaEnrollmentConfirmData> ConfirmEnrollmentAsync(ConfirmMfaEnrollmentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        _secretProtector.EnsureMasterKeyReady();

        var clientIp = _clientIpResolver.ResolveClientIp();
        await _rateLimiter.EnsureAllowedAsync(null, clientIp, ct).ConfigureAwait(false);

        var challenge = await _challengeStore.ValidateActiveAsync(command.ChallengeToken, MfaChallengePurposes.Enrollment, ct).ConfigureAwait(false);
        var accountSubject = AccountSubject(challenge.UserAccountId);

        await _rateLimiter.EnsureAllowedAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        var user = await LoadInteractiveUserForChallengeAsync(challenge.UserAccountId, allowMustChangePassword: false, ct).ConfigureAwait(false);
        var mfa = await ReadUserMfaNoTrackingAsync(user.Id, ct).ConfigureAwait(false);

        if (mfa?.EnabledAt != null)
            throw new MfaAlreadyEnrolledException();

        if (mfa == null || string.IsNullOrWhiteSpace(mfa.PendingSecretCiphertext))
            throw new MfaChallengeInvalidException();

        var reserved = await _challengeStore.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.Enrollment, ct).ConfigureAwait(false);

        if (!reserved)
            throw new MfaChallengeLockedException();

        var now = UtcNow();
        var expectedPendingCiphertext = mfa.PendingSecretCiphertext;
        var rawSecret = _secretProtector.Unprotect(expectedPendingCiphertext, user.Id);
        var provider = _providerRegistry.GetRequired(mfa.FactorType);
        var result = VerifyCode(provider, rawSecret, command.Code, now, lastAcceptedTimestep: null);

        if (!result.IsValid)
        {
            await _rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new MfaVerificationFailedException();
        }

        return await ActivateEnrollmentAndIssueSessionAsync(
            user,
            mfa.FactorType,
            expectedPendingCiphertext,
            result.MatchedTimestep,
            now,
            accountSubject,
            challengeId: challenge.Id,
            ct).ConfigureAwait(false);
    }

    public async Task<LoginResponseData> VerifyLoginChallengeAsync(VerifyMfaChallengeCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var clientIp = _clientIpResolver.ResolveClientIp();
        await _rateLimiter.EnsureAllowedAsync(null, clientIp, ct).ConfigureAwait(false);

        var challenge = await _challengeStore.ValidateActiveAsync(command.ChallengeToken, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);
        var accountSubject = AccountSubject(challenge.UserAccountId);

        await _rateLimiter.EnsureAllowedAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        var user = await LoadInteractiveUserForChallengeAsync(challenge.UserAccountId, allowMustChangePassword: false, ct).ConfigureAwait(false);
        var mfa = await ReadUserMfaNoTrackingAsync(user.Id, ct).ConfigureAwait(false);

        if (mfa == null || mfa.EnabledAt == null || string.IsNullOrWhiteSpace(mfa.SecretCiphertext))
            throw new MfaChallengeInvalidException();

        var reserved = await _challengeStore.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

        if (!reserved)
            throw new MfaChallengeLockedException();

        var hasCode = !string.IsNullOrWhiteSpace(command.Code);
        var hasRecoveryCode = !string.IsNullOrWhiteSpace(command.RecoveryCode);

        if (hasCode == hasRecoveryCode)
        {
            await _rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new MfaVerificationFailedException();
        }

        if (hasCode)
            return await VerifyLoginTotpAsync(user, mfa, challenge, command.Code, accountSubject, clientIp, ct).ConfigureAwait(false);

        return await VerifyLoginRecoveryCodeAsync(user, challenge, command.RecoveryCode, accountSubject, clientIp, ct).ConfigureAwait(false);
    }

    public async Task<MfaStatusDto> GetMyStatusAsync(int userId, CancellationToken ct = default)
    {
        var user = await _repository.QueryNoTracking<UserAccount>(u => u.Id == userId)
            .Select(u => new { u.IsSystem, u.IsService })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var mfa = await ReadUserMfaNoTrackingAsync(userId, ct).ConfigureAwait(false);
        var settings = await ReadAuthenticationSettingsAsync(ct).ConfigureAwait(false);
        var unusedCodes = await _recoveryCodeStore.CountUnusedAsync(userId, ct).ConfigureAwait(false);
        var enabled = mfa?.EnabledAt != null;
        var isInteractiveAccount = user is { IsSystem: false, IsService: false };

        return new MfaStatusDto
        {
            Enabled = enabled,
            FactorType = enabled ? mfa!.FactorType : null,
            EnabledAt = mfa?.EnabledAt,
            UnusedRecoveryCodeCount = unusedCodes,
            RequiredByPolicy = isInteractiveAccount && settings?.RequireTwoFactor == true
        };
    }

    public async Task<MfaEnrollmentSetupDto> StartSelfEnrollmentAsync(int userId, string factorType, CancellationToken ct = default)
    {
        _secretProtector.EnsureMasterKeyReady();

        var user = await LoadInteractiveUserForSelfAsync(userId, ct).ConfigureAwait(false);

        return await StartEnrollmentForUserAsync(user, factorType, ct).ConfigureAwait(false);
    }

    public async Task<MfaEnrollmentConfirmData> ConfirmSelfEnrollmentAsync(int userId, ConfirmSelfMfaEnrollmentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        _secretProtector.EnsureMasterKeyReady();

        var accountSubject = AccountSubject(userId);
        var clientIp = _clientIpResolver.ResolveClientIp();

        await _rateLimiter.EnsureAllowedAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        var user = await LoadInteractiveUserForSelfAsync(userId, ct).ConfigureAwait(false);
        var mfa = await ReadUserMfaNoTrackingAsync(user.Id, ct).ConfigureAwait(false);

        if (mfa?.EnabledAt != null)
            throw new MfaAlreadyEnrolledException();

        if (mfa == null || string.IsNullOrWhiteSpace(mfa.PendingSecretCiphertext))
            throw new MfaVerificationFailedException("Two-factor enrollment has not been started.");

        var now = UtcNow();
        var expectedPendingCiphertext = mfa.PendingSecretCiphertext;
        var rawSecret = _secretProtector.Unprotect(expectedPendingCiphertext, user.Id);
        var provider = _providerRegistry.GetRequired(mfa.FactorType);
        var result = VerifyCode(provider, rawSecret, command.Code, now, lastAcceptedTimestep: null);

        if (!result.IsValid)
        {
            await _rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new MfaVerificationFailedException();
        }

        return await ActivateEnrollmentAndIssueSessionAsync(
            user,
            mfa.FactorType,
            expectedPendingCiphertext,
            result.MatchedTimestep,
            now,
            accountSubject,
            challengeId: null,
            ct).ConfigureAwait(false);
    }

    public async Task DisableSelfAsync(int userId, DisableSelfMfaCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var settings = await ReadAuthenticationSettingsAsync(ct).ConfigureAwait(false);

        if (settings?.RequireTwoFactor == true)
            throw new MfaDisableForbiddenByPolicyException();

        var user = await LoadInteractiveUserForSelfAsync(userId, ct).ConfigureAwait(false);

        await VerifyCurrentPasswordAsync(user, command.CurrentPassword, ct).ConfigureAwait(false);
        await VerifyActiveFactorForSensitiveActionAsync(userId, command.Code, ct).ConfigureAwait(false);

        var now = UtcNow();

        await ExecuteInTransactionAsync(async () =>
        {
            // Re-check policy inside transaction to close the TOCTOU window if an administrator enabled 2FA concurrently.
            var latestSettings = await ReadAuthenticationSettingsAsync(ct).ConfigureAwait(false);
            if (latestSettings?.RequireTwoFactor == true)
                throw new MfaDisableForbiddenByPolicyException();

            var mfa = await FindUserMfaAsync(user.Id, ct).ConfigureAwait(false);

            if (mfa != null)
            {
                ClearMfaEnrollment(mfa, now);
                await _repository.UpdateAsync(mfa, ct).ConfigureAwait(false);
            }

            await _recoveryCodeStore.RevokeAllAsync(user.Id, ct).ConfigureAwait(false);
            await _challengeStore.RevokeUserChallengesAsync(user.Id, ct).ConfigureAwait(false);

            await _eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserTwoFactorDisabled,
                SpaceId = 0,
                DocumentId = user.Id,
                References = new { Document = user.UserName }
            }, ct).ConfigureAwait(false);

            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<RotateRecoveryCodesData> RotateRecoveryCodesAsync(int userId, RotateMfaRecoveryCodesCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var user = await LoadInteractiveUserForSelfAsync(userId, ct).ConfigureAwait(false);

        await VerifyCurrentPasswordAsync(user, command.CurrentPassword, ct).ConfigureAwait(false);
        await VerifyActiveFactorForSensitiveActionAsync(userId, command.Code, ct).ConfigureAwait(false);

        return await ExecuteInTransactionAsync(async () =>
        {
            var generated = await _recoveryCodeStore.GenerateAndReplaceAsync(user.Id, ct).ConfigureAwait(false);

            await _eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserRecoveryCodesRotated,
                SpaceId = 0,
                DocumentId = user.Id,
                References = new { Document = user.UserName }
            }, ct).ConfigureAwait(false);

            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

            return new RotateRecoveryCodesData { RecoveryCodes = generated };
        }, ct).ConfigureAwait(false);
    }

    public async Task ResetUserMfaAsync(int operatorUserId, ResetUserMfaCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        // Validate target eligibility before consuming the operator's TOTP timestep.
        var target = await _repository.FirstOrDefaultAsync<UserAccount>(u => u.Id == command.UserId, ct).ConfigureAwait(false);

        if (target == null)
            throw new UserNotFoundException(command.UserId);

        if (target.IsSystem || target.IsService)
            throw new MfaNotSupportedForAccountException();

        await VerifyActiveFactorForSensitiveActionAsync(operatorUserId, command.OperatorVerificationCode, ct).ConfigureAwait(false);

        var now = UtcNow();

        await ExecuteInTransactionAsync(async () =>
        {
            var targetMfa = await FindUserMfaAsync(target.Id, ct).ConfigureAwait(false);

            if (targetMfa != null)
            {
                ClearMfaEnrollment(targetMfa, now);
                await _repository.UpdateAsync(targetMfa, ct).ConfigureAwait(false);
            }

            await _recoveryCodeStore.RevokeAllAsync(target.Id, ct).ConfigureAwait(false);
            await _challengeStore.RevokeUserChallengesAsync(target.Id, ct).ConfigureAwait(false);

            target.SignInVersion++;
            target.LastModifiedDate = now;
            await _repository.UpdateAsync(target, ct).ConfigureAwait(false);

            await _eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserTwoFactorReset,
                SpaceId = 0,
                DocumentId = target.Id,
                References = new { Document = target.UserName, TargetUserId = target.Id }
            }, ct).ConfigureAwait(false);

            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task VerifyActiveFactorForSensitiveActionAsync(int userId, string code, CancellationToken ct = default)
    {
        var accountSubject = AccountSubject(userId);
        var clientIp = _clientIpResolver.ResolveClientIp();

        await _rateLimiter.EnsureAllowedAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        var mfa = await ReadUserMfaNoTrackingAsync(userId, ct).ConfigureAwait(false);

        if (mfa == null || mfa.EnabledAt == null || string.IsNullOrWhiteSpace(mfa.SecretCiphertext))
            throw new MfaNotEnrolledException();

        var now = UtcNow();
        var rawSecret = _secretProtector.Unprotect(mfa.SecretCiphertext, userId);
        var provider = _providerRegistry.GetRequired(mfa.FactorType);
        var result = VerifyCode(provider, rawSecret, code, now, mfa.LastAcceptedTimestep);

        if (!result.IsValid)
        {
            await _rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new MfaVerificationFailedException();
        }

        if (result.MatchedTimestep.HasValue)
        {
            var matchedTimestep = result.MatchedTimestep.Value;

            var rows = await _repository.ExecuteUpdateAsync<UserAccountMfa>(
                m => m.UserAccountId == userId
                    && m.EnabledAt != null
                    && (m.LastAcceptedTimestep == null || m.LastAcceptedTimestep < matchedTimestep),
                s => s.SetProperty(m => m.LastAcceptedTimestep, matchedTimestep).SetProperty(m => m.UpdatedAt, now),
                ct).ConfigureAwait(false);

            if (rows != 1)
            {
                await _rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
                throw new MfaVerificationFailedException();
            }
        }

        await _rateLimiter.ResetAccountAsync(accountSubject, ct).ConfigureAwait(false);
    }

    public async Task<int> PurgeExpiredRecordsAsync(CancellationToken ct = default)
    {
        var challenges = await _challengeStore.PurgeExpiredAsync(ct).ConfigureAwait(false);
        var buckets = await _rateLimiter.PurgeExpiredAsync(ct).ConfigureAwait(false);

        return challenges + buckets;
    }

    private async Task<MfaEnrollmentSetupDto> StartEnrollmentForUserAsync(UserAccount user, string factorType, CancellationToken ct)
    {
        var requestedFactor = string.IsNullOrWhiteSpace(factorType) ? MfaFactorTypes.Totp : factorType.Trim();
        var provider = _providerRegistry.GetRequired(requestedFactor);
        var existing = await ReadUserMfaNoTrackingAsync(user.Id, ct).ConfigureAwait(false);

        if (existing?.EnabledAt != null)
            throw new MfaAlreadyEnrolledException();

        TwoFactorEnrollmentMaterial material;

        if (existing != null
            && !string.IsNullOrWhiteSpace(existing.PendingSecretCiphertext)
            && string.Equals(existing.FactorType, provider.FactorType, StringComparison.OrdinalIgnoreCase))
        {
            var rawSecret = _secretProtector.Unprotect(existing.PendingSecretCiphertext, user.Id);
            material = provider.BuildEnrollmentFromSecret(rawSecret, _setting.Issuer, user.UserName);
        }
        else
        {
            material = provider.CreateEnrollment(_setting.Issuer, user.UserName);
            var protectedSecret = _secretProtector.Protect(material.RawSecret, user.Id);
            var now = UtcNow();

            if (existing == null)
            {
                var created = new UserAccountMfa
                {
                    UserAccountId = user.Id,
                    FactorType = provider.FactorType,
                    PendingSecretCiphertext = protectedSecret,
                    UpdatedAt = now
                };

                try
                {
                    await _repository.InsertAsync(created, ct).ConfigureAwait(false);
                    await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
                }
                catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
                {
                    _repository.Detach(created);
                    material = await ReadWinningPendingEnrollmentAsync(user, provider, ct).ConfigureAwait(false);
                }
            }
            else
            {
                var updated = await _repository.ExecuteUpdateAsync<UserAccountMfa>(
                    m => m.UserAccountId == user.Id
                        && m.EnabledAt == null
                        && (m.PendingSecretCiphertext == null || m.FactorType != provider.FactorType),
                    s => s.SetProperty(m => m.FactorType, provider.FactorType)
                        .SetProperty(m => m.PendingSecretCiphertext, protectedSecret)
                        .SetProperty(m => m.UpdatedAt, now),
                    ct).ConfigureAwait(false);

                if (updated != 1)
                    material = await ReadWinningPendingEnrollmentAsync(user, provider, ct).ConfigureAwait(false);
            }
        }

        return new MfaEnrollmentSetupDto
        {
            FactorType = provider.FactorType,
            ManualEntryKey = material.ManualEntryKey,
            OtpAuthUri = material.OtpAuthUri,
            Issuer = _setting.Issuer,
            AccountName = user.UserName
        };
    }

    private async Task<TwoFactorEnrollmentMaterial> ReadWinningPendingEnrollmentAsync(
        UserAccount user,
        ITwoFactorFactorProvider provider,
        CancellationToken ct)
    {
        var winner = await ReadUserMfaNoTrackingAsync(user.Id, ct).ConfigureAwait(false);

        if (winner?.EnabledAt != null)
            throw new MfaAlreadyEnrolledException();

        if (winner == null || string.IsNullOrWhiteSpace(winner.PendingSecretCiphertext))
            throw new MfaChallengeInvalidException();

        var rawSecret = _secretProtector.Unprotect(winner.PendingSecretCiphertext, user.Id);
        return provider.BuildEnrollmentFromSecret(rawSecret, _setting.Issuer, user.UserName);
    }

    private async Task<MfaEnrollmentConfirmData> ActivateEnrollmentAndIssueSessionAsync(
        UserAccount user,
        string factorType,
        string expectedPendingCiphertext,
        long? matchedTimestep,
        DateTimeOffset now,
        string accountSubject,
        Guid? challengeId,
        CancellationToken ct)
    {
        return await ExecuteInTransactionAsync(async () =>
        {
            if (challengeId.HasValue)
            {
                var consumed = await _challengeStore.TryConsumeAsync(challengeId.Value, MfaChallengePurposes.Enrollment, ct).ConfigureAwait(false);
                if (!consumed)
                    throw new MfaChallengeInvalidException();
            }

            // Atomic compare-and-set activation: prevents concurrent double-activation or promotion of a stale pending secret.
            var activated = await _repository.ExecuteUpdateAsync<UserAccountMfa>(
                m => m.UserAccountId == user.Id
                    && m.EnabledAt == null
                    && m.PendingSecretCiphertext == expectedPendingCiphertext,
                s => s.SetProperty(m => m.SecretCiphertext, expectedPendingCiphertext)
                    .SetProperty(m => m.PendingSecretCiphertext, (string)null)
                    .SetProperty(m => m.EnabledAt, now)
                    .SetProperty(m => m.LastAcceptedTimestep, matchedTimestep)
                    .SetProperty(m => m.UpdatedAt, now),
                ct).ConfigureAwait(false);

            if (activated != 1)
                throw new MfaAlreadyEnrolledException();

            // Increment sign_in_version and revoke remaining challenges so any pre-enrollment password-only JWTs are invalidated immediately.
            user.SignInVersion++;
            user.LastModifiedDate = now;
            await _repository.UpdateAsync(user, ct).ConfigureAwait(false);

            await _challengeStore.RevokeUserChallengesAsync(user.Id, ct).ConfigureAwait(false);

            var generatedCodes = await _recoveryCodeStore.GenerateAndReplaceAsync(user.Id, ct).ConfigureAwait(false);

            await _eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserTwoFactorEnrolled,
                SpaceId = 0,
                DocumentId = user.Id,
                References = new { Document = user.UserName, FactorType = factorType }
            }, ct).ConfigureAwait(false);

            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

            // Only the hashes are stored. Prepare the complete response before committing the new codes.
            await _rateLimiter.ResetAccountAsync(accountSubject, ct).ConfigureAwait(false);

            var token = _userTokenService.GenerateMfaToken(user, new VerifiedMfaSession(factorType, now));

            return new MfaEnrollmentConfirmData
            {
                Stage = LoginStages.Authenticated,
                FactorType = factorType,
                AccessToken = token.AccessToken,
                ExpiresAtUtc = token.ExpiresAtUtc,
                UserAccount = ToDto(user),
                RecoveryCodes = generatedCodes
            };
        }, ct).ConfigureAwait(false);
    }

    private async Task<LoginResponseData> VerifyLoginTotpAsync(
        UserAccount user,
        UserAccountMfa mfa,
        MfaAuthChallenge challenge,
        string code,
        string accountSubject,
        string clientIp,
        CancellationToken ct)
    {
        var now = UtcNow();
        var rawSecret = _secretProtector.Unprotect(mfa.SecretCiphertext, user.Id);
        var provider = _providerRegistry.GetRequired(mfa.FactorType);
        var result = VerifyCode(provider, rawSecret, code, now, mfa.LastAcceptedTimestep);

        if (!result.IsValid)
        {
            await _rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new MfaVerificationFailedException();
        }

        var succeeded = await ExecuteInTransactionAsync(async () =>
        {
            if (result.MatchedTimestep.HasValue)
            {
                var matchedTimestep = result.MatchedTimestep.Value;

                var updated = await _repository.ExecuteUpdateAsync<UserAccountMfa>(
                    m => m.UserAccountId == user.Id
                        && m.EnabledAt != null
                        && (m.LastAcceptedTimestep == null || m.LastAcceptedTimestep < matchedTimestep),
                    s => s.SetProperty(m => m.LastAcceptedTimestep, matchedTimestep).SetProperty(m => m.UpdatedAt, now),
                    ct).ConfigureAwait(false);

                if (updated != 1)
                    return false;
            }

            var consumed = await _challengeStore.TryConsumeAsync(challenge.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

            if (!consumed)
                throw new MfaChallengeInvalidException();

            return true;
        }, ct).ConfigureAwait(false);

        if (!succeeded)
        {
            await _rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new MfaVerificationFailedException();
        }

        await _rateLimiter.ResetAccountAsync(accountSubject, ct).ConfigureAwait(false);

        var token = _userTokenService.GenerateMfaToken(user, new VerifiedMfaSession(mfa.FactorType, now));

        return new LoginResponseData
        {
            Stage = LoginStages.Authenticated,
            AccessToken = token.AccessToken,
            ExpiresAtUtc = token.ExpiresAtUtc,
            UserAccount = ToDto(user),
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
        var now = UtcNow();

        var result = await ExecuteInTransactionAsync<LoginResponseData>(async () =>
        {
            var consumedCode = await _recoveryCodeStore.TryConsumeAsync(user.Id, recoveryCode, ct).ConfigureAwait(false);

            if (!consumedCode)
                return null;

            var consumedChallenge = await _challengeStore.TryConsumeAsync(challenge.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

            if (!consumedChallenge)
                throw new MfaChallengeInvalidException();

            var trackedMfa = await FindUserMfaAsync(user.Id, ct).ConfigureAwait(false);
            if (trackedMfa != null)
            {
                ClearMfaEnrollment(trackedMfa, now);
                await _repository.UpdateAsync(trackedMfa, ct).ConfigureAwait(false);
            }

            user.SignInVersion++;
            user.LastModifiedDate = now;
            await _repository.UpdateAsync(user, ct).ConfigureAwait(false);

            await _recoveryCodeStore.RevokeAllAsync(user.Id, ct).ConfigureAwait(false);
            await _challengeStore.RevokeUserChallengesAsync(user.Id, ct).ConfigureAwait(false);

            await _eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserRecoveryCodeUsed,
                SpaceId = 0,
                DocumentId = user.Id,
                References = new { Document = user.UserName }
            }, ct).ConfigureAwait(false);

            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

            var enrollment = await CreateEnrollmentChallengeAsync(user, ct).ConfigureAwait(false);
            await _rateLimiter.ResetAccountAsync(accountSubject, ct).ConfigureAwait(false);

            return enrollment;
        }, ct).ConfigureAwait(false);

        if (result != null)
            return result;

        await _rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
        throw new MfaVerificationFailedException();
    }

    private async Task<LoginResponseData> CreateEnrollmentChallengeAsync(UserAccount user, CancellationToken ct)
    {
        var enrollmentChallenge = await _challengeStore.CreateAsync(user.Id, MfaChallengePurposes.Enrollment, ct).ConfigureAwait(false);

        return new LoginResponseData
        {
            Stage = LoginStages.EnrollmentRequired,
            ChallengeToken = enrollmentChallenge.RawToken,
            ChallengeExpiresAtUtc = enrollmentChallenge.ExpiresAtUtc,
            UserAccount = ToDto(user),
            MustChangePassword = false
        };
    }

    private async Task ExecuteInTransactionAsync(Func<Task> action, CancellationToken ct)
    {
        if (_repository.Database == null || _repository.Database.CurrentTransaction != null)
        {
            await action().ConfigureAwait(false);
            return;
        }

        await using var transaction = await _repository.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await action().ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task<T> ExecuteInTransactionAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        if (_repository.Database == null || _repository.Database.CurrentTransaction != null)
            return await action().ConfigureAwait(false);

        await using var transaction = await _repository.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await action().ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }
        catch
        {
            // SaveChanges may have accepted state that the transaction will roll back.
            _repository.ClearChangeTracker();
            throw;
        }
    }

    private async Task VerifyCurrentPasswordAsync(UserAccount user, string currentPassword, CancellationToken ct)
    {
        var accountSubject = AccountSubject(user.Id);
        var clientIp = _clientIpResolver.ResolveClientIp();

        await _rateLimiter.EnsureAllowedAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(currentPassword) ||
            _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword) == PasswordVerificationResult.Failed)
        {
            await _rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new UnauthorizedAccessException("Current password is incorrect");
        }
    }

    private async Task<UserAccount> LoadInteractiveUserForChallengeAsync(int userId, bool allowMustChangePassword, CancellationToken ct)
    {
        var user = await _repository.FirstOrDefaultAsync<UserAccount>(u => u.Id == userId, ct).ConfigureAwait(false);

        if (user == null || user.IsDisabled || user.IsService || user.IsSystem || (!allowMustChangePassword && user.MustChangePassword))
            throw new MfaChallengeInvalidException();

        return user;
    }

    private async Task<UserAccount> LoadInteractiveUserForSelfAsync(int userId, CancellationToken ct)
    {
        var user = await _repository.FirstOrDefaultAsync<UserAccount>(u => u.Id == userId, ct).ConfigureAwait(false);

        if (user == null)
            throw new UserNotFoundException(userId);

        if (user.IsDisabled || user.IsSystem || user.IsService || user.MustChangePassword)
            throw new MfaNotSupportedForAccountException();

        return user;
    }

    private Task<UserAccountMfa> ReadUserMfaNoTrackingAsync(int userId, CancellationToken ct) =>
        _repository.QueryNoTracking<UserAccountMfa>(m => m.UserAccountId == userId).FirstOrDefaultAsync(ct);

    private Task<UserAccountMfa> FindUserMfaAsync(int userId, CancellationToken ct) =>
        _repository.FirstOrDefaultAsync<UserAccountMfa>(m => m.UserAccountId == userId, ct);

    private Task<AuthenticationSettings> ReadAuthenticationSettingsAsync(CancellationToken ct) =>
        _repository.QueryNoTracking<AuthenticationSettings>(s => s.Id == AuthenticationSettings.SingletonId).FirstOrDefaultAsync(ct);

    private DateTimeOffset UtcNow() => _time.GetUtcNow();

    private static string AccountSubject(int userId) => $"user:{userId}";

    private static TwoFactorVerificationResult VerifyCode(
        ITwoFactorFactorProvider provider,
        string rawSecret,
        string code,
        DateTimeOffset utcNow,
        long? lastAcceptedTimestep) =>
        string.IsNullOrWhiteSpace(code)
            ? TwoFactorVerificationResult.Invalid
            : provider.Verify(rawSecret, code, utcNow, lastAcceptedTimestep);

    private static void ClearMfaEnrollment(UserAccountMfa mfa, DateTimeOffset now)
    {
        mfa.SecretCiphertext = null;
        mfa.PendingSecretCiphertext = null;
        mfa.EnabledAt = null;
        mfa.LastAcceptedTimestep = null;
        mfa.UpdatedAt = now;
    }

    private static UserAccountDto ToDto(UserAccount user) => new()
    {
        Id = user.Id,
        UserName = user.UserName,
        DisplayName = user.DisplayName,
        IsSystem = user.IsSystem,
        IsDisabled = user.IsDisabled,
        IsService = user.IsService,
        CreatedDate = user.CreatedDate
    };
}
