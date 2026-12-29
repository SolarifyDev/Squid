using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Events;
using Squid.Core.Settings.Authentication;
using Squid.Message.Commands.Account;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Account;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class MfaAccountManagementService(
    IRepository repository,
    IUnitOfWork unitOfWork,
    IMfaFactorVerificationService factorVerification,
    IMfaChallengeStore challengeStore,
    IMfaRecoveryCodeStore recoveryCodeStore,
    IMfaRateLimiter rateLimiter,
    IMfaClientIpResolver clientIpResolver,
    IAuthorizationService authorizationService,
    IEventService eventService,
    TwoFactorAuthenticationSetting setting,
    IRoleGivingTransaction roleGivingTransaction,
    TimeProvider time = null) : IMfaAccountManagementService
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly PasswordHasher<UserAccount> _passwordHasher = new();

    public async Task<MfaStatusDto> GetMyStatusAsync(int userId, CancellationToken ct = default)
    {
        var user = await repository.QueryNoTracking<UserAccount>(u => u.Id == userId)
            .Select(u => new { u.IsSystem, u.IsService })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var mfa = await MfaServiceSupport.ReadUserMfaNoTrackingAsync(repository, userId, ct).ConfigureAwait(false);
        var settings = await MfaServiceSupport.ReadAuthenticationSettingsAsync(repository, ct).ConfigureAwait(false);
        var userPolicyMode = await MfaServiceSupport.ReadUserTwoFactorPolicyModeNoTrackingAsync(repository, userId, ct).ConfigureAwait(false);
        var unusedCodes = await recoveryCodeStore.CountUnusedAsync(userId, ct).ConfigureAwait(false);
        var enabled = mfa?.EnabledAt != null;
        var isInteractiveAccount = user is { IsSystem: false, IsService: false };

        return new MfaStatusDto
        {
            Enabled = enabled,
            FactorType = enabled ? mfa!.FactorType : null,
            EnabledAt = mfa?.EnabledAt,
            UnusedRecoveryCodeCount = unusedCodes,
            RequiredByPolicy = isInteractiveAccount && MfaServiceSupport.IsTwoFactorRequiredForUser(settings?.RequireTwoFactor == true, userPolicyMode)
        };
    }

    public async Task DisableSelfAsync(int userId, DisableSelfMfaCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var settings = await MfaServiceSupport.ReadAuthenticationSettingsAsync(repository, ct).ConfigureAwait(false);
        var userPolicyMode = await MfaServiceSupport.ReadUserTwoFactorPolicyModeNoTrackingAsync(repository, userId, ct).ConfigureAwait(false);

        if (MfaServiceSupport.IsTwoFactorRequiredForUser(settings?.RequireTwoFactor == true, userPolicyMode))
            throw new MfaDisableForbiddenByPolicyException();

        var user = await MfaServiceSupport.LoadInteractiveUserForSelfAsync(repository, userId, ct).ConfigureAwait(false);

        await VerifyCurrentPasswordAsync(user, command.CurrentPassword, ct).ConfigureAwait(false);

        var now = _time.GetUtcNow();

        await factorVerification.ExecuteWithVerifiedActiveFactorAsync(userId, command.Code, async token =>
        {
            // Acquire a row-level FOR SHARE lock on PostgreSQL (or re-read in tests) to close the READ COMMITTED TOCTOU window
            // if an administrator updates global 2FA or per-user include/exclude overrides concurrently.
            if (await IsTwoFactorRequiredForUserWithShareLockAsync(user.Id, token).ConfigureAwait(false))
                throw new MfaDisableForbiddenByPolicyException();

            var mfa = await MfaServiceSupport.FindUserMfaAsync(repository, user.Id, token).ConfigureAwait(false);

            if (mfa != null)
            {
                MfaServiceSupport.ClearMfaEnrollment(mfa, now);
                await repository.UpdateAsync(mfa, token).ConfigureAwait(false);
            }

            await recoveryCodeStore.RevokeAllAsync(user.Id, token).ConfigureAwait(false);
            await challengeStore.RevokeUserChallengesAsync(user.Id, token).ConfigureAwait(false);

            await eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserTwoFactorDisabled,
                SpaceId = 0,
                DocumentId = user.Id,
                References = new DocumentEventReferences
                {
                    DocumentType = nameof(UserAccount),
                    Name = user.UserName,
                    DocumentId = user.Id
                }
            }, token).ConfigureAwait(false);

            await unitOfWork.SaveChangesAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<RotateRecoveryCodesData> RotateRecoveryCodesAsync(int userId, RotateMfaRecoveryCodesCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var user = await MfaServiceSupport.LoadInteractiveUserForSelfAsync(repository, userId, ct).ConfigureAwait(false);

        await VerifyCurrentPasswordAsync(user, command.CurrentPassword, ct).ConfigureAwait(false);

        return await factorVerification.ExecuteWithVerifiedActiveFactorAsync(userId, command.Code, async token =>
        {
            var generated = await recoveryCodeStore.GenerateAndReplaceAsync(user.Id, token).ConfigureAwait(false);

            await eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserRecoveryCodesRotated,
                SpaceId = 0,
                DocumentId = user.Id,
                References = new DocumentEventReferences
                {
                    DocumentType = nameof(UserAccount),
                    Name = user.UserName,
                    DocumentId = user.Id
                }
            }, token).ConfigureAwait(false);

            await unitOfWork.SaveChangesAsync(token).ConfigureAwait(false);

            return new RotateRecoveryCodesData { RecoveryCodes = generated };
        }, ct).ConfigureAwait(false);
    }

    public async Task ResetUserMfaAsync(int operatorUserId, ResetUserMfaCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        // Validate target eligibility and privilege boundaries before consuming the operator's verification code.
        var target = await MfaServiceSupport.ReadUserSnapshotAsync(repository, command.UserId, ct).ConfigureAwait(false);

        if (target == null)
            throw new UserNotFoundException(command.UserId);

        if (target.IsSystem || target.IsService)
            throw new MfaNotSupportedForAccountException();

        if (target.Id == operatorUserId)
            throw new MfaSelfResetNotAllowedException();

        await EnsureResetPermissionBoundaryAsync(target.Id, operatorUserId, ct).ConfigureAwait(false);

        var now = _time.GetUtcNow();

        await factorVerification.ExecuteWithVerifiedActiveFactorAsync(operatorUserId, command.OperatorVerificationCode, [target.Id], async token =>
        {
            // Role membership changes use the same transaction-level lock. Acquire it
            // before the protected permission recheck so a target cannot be promoted
            // between that decision and the reset commit.
            await roleGivingTransaction.AcquireLockAsync(token).ConfigureAwait(false);

            // Target roles may change while the operator enters a valid code. Recheck inside the
            // locked transaction so a UserEdit-only operator cannot reset a newly promoted admin.
            await EnsureResetPermissionBoundaryAsync(target.Id, operatorUserId, token).ConfigureAwait(false);

            var targetMfa = await MfaServiceSupport.FindUserMfaAsync(repository, target.Id, token).ConfigureAwait(false);

            if (targetMfa != null)
            {
                MfaServiceSupport.ClearMfaEnrollment(targetMfa, now);
                await repository.UpdateAsync(targetMfa, token).ConfigureAwait(false);
            }

            await recoveryCodeStore.RevokeAllAsync(target.Id, token).ConfigureAwait(false);
            await challengeStore.RevokeUserChallengesAsync(target.Id, token).ConfigureAwait(false);

            await MfaServiceSupport.BumpUserSignInVersionAsync(repository, unitOfWork, target, operatorUserId, now.UtcDateTime, token).ConfigureAwait(false);

            await eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserTwoFactorReset,
                SpaceId = 0,
                DocumentId = target.Id,
                References = new DocumentEventReferences
                {
                    DocumentType = nameof(UserAccount),
                    Name = target.UserName,
                    DocumentId = target.Id
                }
            }, token).ConfigureAwait(false);

            await unitOfWork.SaveChangesAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async Task EnsureResetPermissionBoundaryAsync(int targetUserId, int operatorUserId, CancellationToken ct)
    {
        var targetAdminCheck = await authorizationService.CheckPermissionAsync(new PermissionCheckRequest
        {
            UserId = targetUserId,
            Permission = Permission.AdministerSystem
        }, ct).ConfigureAwait(false);

        if (!targetAdminCheck.IsAuthorized)
            return;

        await authorizationService.EnsurePermissionAsync(new PermissionCheckRequest
        {
            UserId = operatorUserId,
            Permission = Permission.AdministerSystem
        }, ct).ConfigureAwait(false);
    }

    public async Task<int> PurgeExpiredRecordsAsync(CancellationToken ct = default)
    {
        var challenges = await challengeStore.PurgeExpiredAsync(ct).ConfigureAwait(false);
        var buckets = await rateLimiter.PurgeExpiredAsync(ct).ConfigureAwait(false);
        var pendingCutoff = MfaServiceSupport.PendingEnrollmentCutoff(setting, _time.GetUtcNow());
        var stalePending = await PurgeStalePendingEnrollmentsAsync(pendingCutoff, ct).ConfigureAwait(false);

        return challenges + buckets + stalePending;
    }

    private async Task<int> PurgeStalePendingEnrollmentsAsync(DateTimeOffset pendingCutoff, CancellationToken ct)
    {
        if (repository.Database == null || !repository.Database.IsRelational())
        {
            return await repository.ExecuteDeleteAsync<UserAccountMfa>(
                m => m.EnabledAt == null && m.SecretCiphertext == null && !m.ReenrollmentRequired && m.UpdatedAt <= pendingCutoff,
                ct).ConfigureAwait(false);
        }

        var totalDeleted = 0;
        for (var batch = 0; batch < MfaServiceSupport.MaxPurgeBatches; batch++)
        {
            var deleted = await repository.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM user_account_mfa
                WHERE ctid IN (
                    SELECT ctid FROM user_account_mfa
                    WHERE enabled_at IS NULL
                      AND secret_ciphertext IS NULL
                      AND reenrollment_required = false
                      AND updated_at <= {pendingCutoff}
                    LIMIT {MfaServiceSupport.PurgeBatchSize}
                )
                """, ct).ConfigureAwait(false);

            totalDeleted += deleted;

            if (deleted < MfaServiceSupport.PurgeBatchSize)
                break;
        }

        return totalDeleted;
    }

    private async Task<bool> IsTwoFactorRequiredForUserWithShareLockAsync(int userId, CancellationToken ct)
    {
        bool globalRequired;

        if (repository.Database != null && repository.Database.IsRelational())
        {
            // The migration seeds the singleton. Lock it directly, since even an INSERT that
            // would do nothing can wait on a concurrent update before we reach FOR SHARE.
            var policy = repository.Database.SqlQueryRaw<bool>(
                "SELECT require_two_factor AS \"Value\" FROM authentication_settings WHERE id = {0} FOR SHARE",
                AuthenticationSettings.SingletonId);
            var existing = await policy.ToListAsync(ct).ConfigureAwait(false);

            if (existing.Count != 0)
            {
                globalRequired = existing.Single();
            }
            else
            {
                await repository.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO authentication_settings (id, require_two_factor, two_factor_policy_version)
                    VALUES ({AuthenticationSettings.SingletonId}, false, 0)
                    ON CONFLICT (id) DO NOTHING
                    """, ct).ConfigureAwait(false);

                globalRequired = (await policy.ToListAsync(ct).ConfigureAwait(false)).Single();
            }
        }
        else
        {
            var latestSettings = await MfaServiceSupport.ReadAuthenticationSettingsAsync(repository, ct).ConfigureAwait(false);
            globalRequired = latestSettings?.RequireTwoFactor == true;
        }

        // AuthenticationSettingsService acquires FOR UPDATE on authentication_settings before editing
        // user_two_factor_policy, so reading the override after FOR SHARE sees the committed override state.
        var userPolicyMode = await MfaServiceSupport.ReadUserTwoFactorPolicyModeNoTrackingAsync(repository, userId, ct).ConfigureAwait(false);

        return MfaServiceSupport.IsTwoFactorRequiredForUser(globalRequired, userPolicyMode);
    }

    private async Task VerifyCurrentPasswordAsync(UserAccount user, string currentPassword, CancellationToken ct)
    {
        var accountSubject = MfaServiceSupport.AccountSubject(user.Id);
        var clientIp = clientIpResolver.ResolveClientIp();

        await rateLimiter.EnsureAllowedAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
        await rateLimiter.AcquireAttemptAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(currentPassword) ||
            _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword) == PasswordVerificationResult.Failed)
        {
            await MfaServiceSupport.TryAuditAccountLockoutAsync(rateLimiter, eventService, unitOfWork, user.Id, user.UserName).ConfigureAwait(false);
            throw new UnauthorizedAccessException("Current password is incorrect");
        }

        // Password matched; refund the password-check slot so the subsequent factor verification owns the single attempt.
        await rateLimiter.RefundAttemptAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
    }
}
