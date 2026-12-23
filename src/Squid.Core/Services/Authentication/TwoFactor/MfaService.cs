using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Events;
using Squid.Core.Settings.Authentication;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Account;
using Squid.Message.Models.Authorization;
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
    private readonly IAuthorizationService _authorizationService;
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
        IAuthorizationService authorizationService,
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
        _authorizationService = authorizationService;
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

        var challenge = await ValidateActiveChallengeOrRecordIpFailureAsync(command.ChallengeToken, MfaChallengePurposes.PasswordChange, clientIp, ct).ConfigureAwait(false);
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
            await SaveChangesHandlingUserConcurrencyAsync(user.Id, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return await EvaluatePostPasswordLoginAsync(user, ct).ConfigureAwait(false);
    }

    public async Task<MfaEnrollmentSetupDto> StartEnrollmentAsync(StartMfaEnrollmentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        _secretProtector.EnsureMasterKeyReady();

        var clientIp = _clientIpResolver.ResolveClientIp();
        await _rateLimiter.EnsureAllowedAsync(null, clientIp, ct).ConfigureAwait(false);

        var challenge = await ValidateActiveChallengeOrRecordIpFailureAsync(command.ChallengeToken, MfaChallengePurposes.Enrollment, clientIp, ct).ConfigureAwait(false);
        await _rateLimiter.EnsureAllowedAsync(AccountSubject(challenge.UserAccountId), null, ct).ConfigureAwait(false);

        var user = await LoadInteractiveUserForChallengeAsync(challenge.UserAccountId, allowMustChangePassword: false, ct).ConfigureAwait(false);

        return await StartEnrollmentForUserAsync(user, command.FactorType, isChallengeFlow: true, ct).ConfigureAwait(false);
    }

    public async Task<MfaEnrollmentConfirmData> ConfirmEnrollmentAsync(ConfirmMfaEnrollmentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        _secretProtector.EnsureMasterKeyReady();

        var clientIp = _clientIpResolver.ResolveClientIp();
        await _rateLimiter.EnsureAllowedAsync(null, clientIp, ct).ConfigureAwait(false);

        var challenge = await ValidateActiveChallengeOrRecordIpFailureAsync(command.ChallengeToken, MfaChallengePurposes.Enrollment, clientIp, ct).ConfigureAwait(false);
        var accountSubject = AccountSubject(challenge.UserAccountId);

        await _rateLimiter.EnsureAllowedAsync(accountSubject, null, ct).ConfigureAwait(false);

        var user = await LoadInteractiveUserForChallengeAsync(challenge.UserAccountId, allowMustChangePassword: false, ct).ConfigureAwait(false);
        var mfa = await ReadUserMfaNoTrackingAsync(user.Id, ct).ConfigureAwait(false);

        if (mfa?.EnabledAt != null)
            throw new MfaAlreadyEnrolledException();

        if (mfa == null || string.IsNullOrWhiteSpace(mfa.PendingSecretCiphertext))
            throw new MfaChallengeInvalidException();

        var now = UtcNow();
        if (mfa.UpdatedAt <= PendingEnrollmentCutoff(now))
            throw new MfaChallengeExpiredException();

        var reserved = await _challengeStore.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.Enrollment, ct).ConfigureAwait(false);

        if (!reserved)
            await ThrowReservationFailureAsync(challenge.Id, MfaChallengePurposes.Enrollment, ct).ConfigureAwait(false);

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

        var challenge = await ValidateActiveChallengeOrRecordIpFailureAsync(command.ChallengeToken, MfaChallengePurposes.LoginVerify, clientIp, ct).ConfigureAwait(false);
        var accountSubject = AccountSubject(challenge.UserAccountId);

        await _rateLimiter.EnsureAllowedAsync(accountSubject, null, ct).ConfigureAwait(false);

        var user = await LoadInteractiveUserForChallengeAsync(challenge.UserAccountId, allowMustChangePassword: false, ct).ConfigureAwait(false);
        var mfa = await ReadUserMfaNoTrackingAsync(user.Id, ct).ConfigureAwait(false);

        if (mfa == null || mfa.EnabledAt == null || string.IsNullOrWhiteSpace(mfa.SecretCiphertext))
            throw new MfaChallengeInvalidException();

        var hasCode = !string.IsNullOrWhiteSpace(command.Code);
        var hasRecoveryCode = !string.IsNullOrWhiteSpace(command.RecoveryCode);

        if (hasCode == hasRecoveryCode)
            throw new MfaVerificationFailedException("Provide either a verification code or a recovery code.");

        var reserved = await _challengeStore.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

        if (!reserved)
            await ThrowReservationFailureAsync(challenge.Id, MfaChallengePurposes.LoginVerify, ct).ConfigureAwait(false);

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

        await _rateLimiter.EnsureAllowedAsync(AccountSubject(userId), _clientIpResolver.ResolveClientIp(), ct).ConfigureAwait(false);

        var user = await LoadInteractiveUserForSelfAsync(userId, ct).ConfigureAwait(false);

        return await StartEnrollmentForUserAsync(user, factorType, isChallengeFlow: false, ct).ConfigureAwait(false);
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
        if (mfa.UpdatedAt <= PendingEnrollmentCutoff(now))
            throw new MfaVerificationFailedException("Two-factor enrollment has expired. Please start enrollment again.");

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

        var now = UtcNow();

        await ExecuteWithVerifiedActiveFactorAsync(userId, command.Code, async token =>
        {
            // Acquire a row-level FOR SHARE lock on PostgreSQL (or re-read in tests) to close the READ COMMITTED TOCTOU window
            // if an administrator enables global 2FA concurrently.
            if (await ReadRequireTwoFactorWithShareLockAsync(token).ConfigureAwait(false))
                throw new MfaDisableForbiddenByPolicyException();

            var mfa = await FindUserMfaAsync(user.Id, token).ConfigureAwait(false);

            if (mfa != null)
            {
                ClearMfaEnrollment(mfa, now);
                await _repository.UpdateAsync(mfa, token).ConfigureAwait(false);
            }

            await _recoveryCodeStore.RevokeAllAsync(user.Id, token).ConfigureAwait(false);
            await _challengeStore.RevokeUserChallengesAsync(user.Id, token).ConfigureAwait(false);

            await _eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserTwoFactorDisabled,
                SpaceId = 0,
                DocumentId = user.Id,
                References = new { Document = user.UserName }
            }, token).ConfigureAwait(false);

            await _unitOfWork.SaveChangesAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<RotateRecoveryCodesData> RotateRecoveryCodesAsync(int userId, RotateMfaRecoveryCodesCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var user = await LoadInteractiveUserForSelfAsync(userId, ct).ConfigureAwait(false);

        await VerifyCurrentPasswordAsync(user, command.CurrentPassword, ct).ConfigureAwait(false);

        return await ExecuteWithVerifiedActiveFactorAsync(userId, command.Code, async token =>
        {
            var generated = await _recoveryCodeStore.GenerateAndReplaceAsync(user.Id, token).ConfigureAwait(false);

            await _eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserRecoveryCodesRotated,
                SpaceId = 0,
                DocumentId = user.Id,
                References = new { Document = user.UserName }
            }, token).ConfigureAwait(false);

            await _unitOfWork.SaveChangesAsync(token).ConfigureAwait(false);

            return new RotateRecoveryCodesData { RecoveryCodes = generated };
        }, ct).ConfigureAwait(false);
    }

    public async Task ResetUserMfaAsync(int operatorUserId, ResetUserMfaCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        // Validate target eligibility and privilege boundaries before consuming the operator's verification code.
        var target = await _repository.FirstOrDefaultAsync<UserAccount>(u => u.Id == command.UserId, ct).ConfigureAwait(false);

        if (target == null)
            throw new UserNotFoundException(command.UserId);

        if (target.IsSystem || target.IsService)
            throw new MfaNotSupportedForAccountException();

        if (target.Id == operatorUserId)
            throw new MfaSelfResetNotAllowedException();

        var targetAdminCheck = await _authorizationService.CheckPermissionAsync(new PermissionCheckRequest
        {
            UserId = target.Id,
            Permission = Permission.AdministerSystem
        }, ct).ConfigureAwait(false);

        if (targetAdminCheck.IsAuthorized)
        {
            await _authorizationService.EnsurePermissionAsync(new PermissionCheckRequest
            {
                UserId = operatorUserId,
                Permission = Permission.AdministerSystem
            }, ct).ConfigureAwait(false);
        }

        var now = UtcNow();

        await ExecuteWithVerifiedActiveFactorAsync(operatorUserId, command.OperatorVerificationCode, async token =>
        {
            var targetMfa = await FindUserMfaAsync(target.Id, token).ConfigureAwait(false);

            if (targetMfa != null)
            {
                ClearMfaEnrollment(targetMfa, now);
                await _repository.UpdateAsync(targetMfa, token).ConfigureAwait(false);
            }

            await _recoveryCodeStore.RevokeAllAsync(target.Id, token).ConfigureAwait(false);
            await _challengeStore.RevokeUserChallengesAsync(target.Id, token).ConfigureAwait(false);

            target.SignInVersion++;
            target.LastModifiedDate = now;
            await _repository.UpdateAsync(target, token).ConfigureAwait(false);

            await _eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserTwoFactorReset,
                SpaceId = 0,
                DocumentId = target.Id,
                References = new { Document = target.UserName, TargetUserId = target.Id }
            }, token).ConfigureAwait(false);

            await SaveChangesHandlingUserConcurrencyAsync(target.Id, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public Task VerifyActiveFactorForSensitiveActionAsync(int userId, string code, CancellationToken ct = default) =>
        ExecuteWithVerifiedActiveFactorAsync(userId, code, _ => Task.CompletedTask, ct);

    public async Task ExecuteWithVerifiedActiveFactorAsync(int userId, string code, Func<CancellationToken, Task> action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        await ExecuteWithVerifiedActiveFactorAsync(userId, code, async token =>
        {
            await action(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    public async Task<T> ExecuteWithVerifiedActiveFactorAsync<T>(int userId, string code, Func<CancellationToken, Task<T>> action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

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
            // Record failure outside any DB transaction so it is never rolled back.
            await _rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new MfaVerificationFailedException();
        }

        try
        {
            return await ExecuteInTransactionAsync(async () =>
            {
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
                        throw new MfaTimestepReplayDetectedException();
                }

                var outcome = await action(ct).ConfigureAwait(false);

                await _rateLimiter.ResetAccountAsync(accountSubject, ct).ConfigureAwait(false);

                return outcome;
            }, ct).ConfigureAwait(false);
        }
        catch (MfaTimestepReplayDetectedException)
        {
            await _rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new MfaVerificationFailedException();
        }
    }

    public async Task<int> PurgeExpiredRecordsAsync(CancellationToken ct = default)
    {
        var challenges = await _challengeStore.PurgeExpiredAsync(ct).ConfigureAwait(false);
        var buckets = await _rateLimiter.PurgeExpiredAsync(ct).ConfigureAwait(false);
        var pendingCutoff = PendingEnrollmentCutoff(UtcNow());
        var stalePending = await _repository.ExecuteDeleteAsync<UserAccountMfa>(
            m => m.EnabledAt == null && m.SecretCiphertext == null && m.UpdatedAt <= pendingCutoff,
            ct).ConfigureAwait(false);

        return challenges + buckets + stalePending;
    }

    private async Task<MfaEnrollmentSetupDto> StartEnrollmentForUserAsync(UserAccount user, string factorType, bool isChallengeFlow, CancellationToken ct)
    {
        var requestedFactor = string.IsNullOrWhiteSpace(factorType) ? MfaFactorTypes.Totp : factorType.Trim();
        var provider = _providerRegistry.GetRequired(requestedFactor);
        var existing = await ReadUserMfaNoTrackingAsync(user.Id, ct).ConfigureAwait(false);

        if (existing?.EnabledAt != null)
            throw new MfaAlreadyEnrolledException();

        var now = UtcNow();
        var pendingCutoff = PendingEnrollmentCutoff(now);
        var effectiveFactorType = provider.FactorType;
        TwoFactorEnrollmentMaterial material = null;

        if (existing != null
            && !string.IsNullOrWhiteSpace(existing.PendingSecretCiphertext)
            && string.Equals(existing.FactorType, provider.FactorType, StringComparison.OrdinalIgnoreCase)
            && existing.UpdatedAt > pendingCutoff)
        {
            try
            {
                var rawSecret = _secretProtector.Unprotect(existing.PendingSecretCiphertext, user.Id);
                material = provider.BuildEnrollmentFromSecret(rawSecret, _setting.Issuer, user.UserName);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidOperationException && ex is not MfaMasterKeyRequiredException)
            {
                Log.Warning(ex, "Stored pending MFA secret for user {UserId} could not be decrypted; regenerating a fresh pending enrollment secret.", user.Id);
            }
        }

        if (material == null)
        {
            material = provider.CreateEnrollment(_setting.Issuer, user.UserName);
            var protectedSecret = _secretProtector.Protect(material.RawSecret, user.Id);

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
                    (effectiveFactorType, material) = await ReadWinningPendingEnrollmentAsync(user, isChallengeFlow, ct).ConfigureAwait(false);
                }
            }
            else
            {
                var previousPending = existing.PendingSecretCiphertext;
                var updated = await _repository.ExecuteUpdateAsync<UserAccountMfa>(
                    m => m.UserAccountId == user.Id
                        && m.EnabledAt == null
                        && m.PendingSecretCiphertext == previousPending,
                    s => s.SetProperty(m => m.FactorType, provider.FactorType)
                        .SetProperty(m => m.PendingSecretCiphertext, protectedSecret)
                        .SetProperty(m => m.UpdatedAt, now),
                    ct).ConfigureAwait(false);

                if (updated != 1)
                    (effectiveFactorType, material) = await ReadWinningPendingEnrollmentAsync(user, isChallengeFlow, ct).ConfigureAwait(false);
            }
        }

        return new MfaEnrollmentSetupDto
        {
            FactorType = effectiveFactorType,
            ManualEntryKey = material.ManualEntryKey,
            OtpAuthUri = material.OtpAuthUri,
            Issuer = _setting.Issuer,
            AccountName = user.UserName
        };
    }

    private async Task<(string FactorType, TwoFactorEnrollmentMaterial Material)> ReadWinningPendingEnrollmentAsync(
        UserAccount user,
        bool isChallengeFlow,
        CancellationToken ct)
    {
        var winner = await ReadUserMfaNoTrackingAsync(user.Id, ct).ConfigureAwait(false);

        if (winner?.EnabledAt != null)
            throw new MfaAlreadyEnrolledException();

        if (winner == null || string.IsNullOrWhiteSpace(winner.PendingSecretCiphertext))
        {
            throw isChallengeFlow
                ? new MfaChallengeInvalidException()
                : new MfaVerificationFailedException("Two-factor enrollment state changed. Please start enrollment again.");
        }

        var winnerProvider = _providerRegistry.GetRequired(winner.FactorType);
        var rawSecret = _secretProtector.Unprotect(winner.PendingSecretCiphertext, user.Id);
        return (winnerProvider.FactorType, winnerProvider.BuildEnrollmentFromSecret(rawSecret, _setting.Issuer, user.UserName));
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
            {
                var latest = await ReadUserMfaNoTrackingAsync(user.Id, ct).ConfigureAwait(false);
                if (latest?.EnabledAt != null)
                    throw new MfaAlreadyEnrolledException();

                throw challengeId.HasValue
                    ? new MfaChallengeInvalidException()
                    : new MfaVerificationFailedException("Two-factor enrollment state changed. Please start enrollment again.");
            }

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
                ActorUserId = user.Id,
                ActorUsername = user.UserName,
                References = new { Document = user.UserName, FactorType = factorType }
            }, ct).ConfigureAwait(false);

            await SaveChangesHandlingUserConcurrencyAsync(user.Id, ct).ConfigureAwait(false);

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
                ActorUserId = user.Id,
                ActorUsername = user.UserName,
                References = new { Document = user.UserName }
            }, ct).ConfigureAwait(false);

            await SaveChangesHandlingUserConcurrencyAsync(user.Id, ct).ConfigureAwait(false);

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

    private async Task<MfaAuthChallenge> ValidateActiveChallengeOrRecordIpFailureAsync(
        string rawToken,
        string expectedPurpose,
        string clientIp,
        CancellationToken ct)
    {
        try
        {
            return await _challengeStore.ValidateActiveAsync(rawToken, expectedPurpose, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MfaChallengeInvalidException or MfaChallengeExpiredException or MfaChallengeLockedException)
        {
            await _rateLimiter.RecordFailureAsync(null, clientIp, ct).ConfigureAwait(false);
            throw;
        }
    }

    private async Task ThrowReservationFailureAsync(Guid challengeId, string expectedPurpose, CancellationToken ct)
    {
        var latest = await _challengeStore.GetByIdAsync(challengeId, ct).ConfigureAwait(false);

        if (latest == null || !string.Equals(latest.Purpose, expectedPurpose, StringComparison.Ordinal) || latest.ConsumedAt != null)
            throw new MfaChallengeInvalidException();

        if (latest.ExpiresAt <= UtcNow())
            throw new MfaChallengeExpiredException();

        throw new MfaChallengeLockedException();
    }

    private async Task<bool> ReadRequireTwoFactorWithShareLockAsync(CancellationToken ct)
    {
        if (_repository.Database != null && _repository.Database.IsRelational())
        {
            await _repository.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO authentication_settings (id, require_two_factor, two_factor_policy_version)
                VALUES ({AuthenticationSettings.SingletonId}, false, 0)
                ON CONFLICT (id) DO NOTHING
                """, ct).ConfigureAwait(false);

            return await _repository.Database
                .SqlQueryRaw<bool>("SELECT require_two_factor AS \"Value\" FROM authentication_settings WHERE id = {0} FOR SHARE", AuthenticationSettings.SingletonId)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        var latestSettings = await ReadAuthenticationSettingsAsync(ct).ConfigureAwait(false);
        return latestSettings?.RequireTwoFactor == true;
    }

    private async Task SaveChangesHandlingUserConcurrencyAsync(int userId, CancellationToken ct)
    {
        try
        {
            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            _repository.ClearChangeTracker();
            throw new UserAccountConcurrentChangeException(userId);
        }
    }

    private Task ExecuteInTransactionAsync(Func<Task> action, CancellationToken ct) =>
        ExecuteInTransactionAsync(async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        }, ct);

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

    private DateTimeOffset PendingEnrollmentCutoff(DateTimeOffset now) =>
        now.AddSeconds(-_setting.ChallengeLifetimeSeconds);

    private sealed class MfaTimestepReplayDetectedException : Exception;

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
