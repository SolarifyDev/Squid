using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Settings.Authentication;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Account;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Authentication.TwoFactor;

internal static class MfaServiceSupport
{
    public const int PurgeBatchSize = 5000;
    public const int MaxPurgeBatches = 100;

    public static string AccountSubject(int userId) => $"user:{userId}";

    public static async Task TryRefundAttemptOnNonVerificationErrorAsync(
        IMfaRateLimiter rateLimiter,
        string accountSubject,
        string clientIp)
    {
        try
        {
            await rateLimiter.RefundAttemptAsync(accountSubject, clientIp, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to refund MFA rate-limit attempt slot after a non-verification error.");
        }
    }

    public static DateTimeOffset PendingEnrollmentCutoff(TwoFactorAuthenticationSetting setting, DateTimeOffset now) =>
        now.AddSeconds(-setting.ChallengeLifetimeSeconds);

    public static DateTimeOffset PendingEnrollmentReuseCutoff(TwoFactorAuthenticationSetting setting, DateTimeOffset now) =>
        now.AddSeconds(-Math.Max(1, setting.ChallengeLifetimeSeconds / 2));

    public static async Task<bool> TryAdvanceReplayTimestepAsync(
        IRepository repository,
        int userId,
        string expectedFactorType,
        string expectedSecretCiphertext,
        long matchedTimestep,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var rows = await repository.ExecuteUpdateAsync<UserAccountMfa>(
            m => m.UserAccountId == userId
                && m.EnabledAt != null
                && m.FactorType == expectedFactorType
                && m.SecretCiphertext == expectedSecretCiphertext
                && (m.LastAcceptedTimestep == null || m.LastAcceptedTimestep < matchedTimestep),
            s => s.SetProperty(m => m.LastAcceptedTimestep, matchedTimestep).SetProperty(m => m.UpdatedAt, now),
            ct).ConfigureAwait(false);

        return rows == 1;
    }

    /// <summary>
    /// Confirms that the factor which produced a verification result is still the
    /// enabled factor on the account. Time-step based factors also advance their
    /// replay marker atomically. Factors whose provider does not return a time step
    /// still need the identity check so a concurrent reset cannot turn an old proof
    /// into a successful login or sensitive action.
    /// </summary>
    public static async Task<bool> TryConfirmFactorSnapshotAsync(
        IRepository repository,
        int userId,
        string expectedFactorType,
        string expectedSecretCiphertext,
        long? matchedTimestep,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (matchedTimestep.HasValue)
        {
            return await TryAdvanceReplayTimestepAsync(
                repository,
                userId,
                expectedFactorType,
                expectedSecretCiphertext,
                matchedTimestep.Value,
                now,
                ct).ConfigureAwait(false);
        }

        var current = await repository.FirstOrDefaultAsync<UserAccountMfa>(
            m => m.UserAccountId == userId
                && m.EnabledAt != null
                && m.FactorType == expectedFactorType
                && m.SecretCiphertext == expectedSecretCiphertext,
            ct).ConfigureAwait(false);

        return current != null;
    }

    public static TwoFactorVerificationResult VerifyCode(
        ITwoFactorFactorProvider provider,
        string rawSecret,
        string code,
        DateTimeOffset utcNow,
        long? lastAcceptedTimestep) =>
        string.IsNullOrWhiteSpace(code)
            ? TwoFactorVerificationResult.Invalid
            : provider.Verify(rawSecret, code, utcNow, lastAcceptedTimestep);

    public static void ClearMfaEnrollment(UserAccountMfa mfa, DateTimeOffset now, bool reenrollmentRequired = false)
    {
        mfa.SecretCiphertext = null;
        mfa.PendingSecretCiphertext = null;
        mfa.PendingEnrollmentScope = null;
        mfa.EnabledAt = null;
        mfa.LastAcceptedTimestep = null;
        mfa.ReenrollmentRequired = reenrollmentRequired;
        mfa.UpdatedAt = now;
    }

    public static UserAccountDto ToDto(UserAccount user, bool twoFactorEnabled = false) => new()
    {
        Id = user.Id,
        UserName = user.UserName,
        DisplayName = user.DisplayName,
        IsSystem = user.IsSystem,
        IsDisabled = user.IsDisabled,
        IsService = user.IsService,
        TwoFactorEnabled = twoFactorEnabled,
        CreatedDate = user.CreatedDate
    };

    public static Task<UserAccountMfa> ReadUserMfaNoTrackingAsync(IRepository repository, int userId, CancellationToken ct) =>
        repository.QueryNoTracking<UserAccountMfa>(m => m.UserAccountId == userId).FirstOrDefaultAsync(ct);

    public static Task<UserAccountMfa> FindUserMfaAsync(IRepository repository, int userId, CancellationToken ct) =>
        repository.FirstOrDefaultAsync<UserAccountMfa>(m => m.UserAccountId == userId, ct);

    public static Task<AuthenticationSettings> ReadAuthenticationSettingsAsync(IRepository repository, CancellationToken ct) =>
        repository.QueryNoTracking<AuthenticationSettings>(s => s.Id == AuthenticationSettings.SingletonId).FirstOrDefaultAsync(ct);

    public static Task<string> ReadUserTwoFactorPolicyModeNoTrackingAsync(IRepository repository, int userId, CancellationToken ct) =>
        repository.QueryNoTracking<UserTwoFactorPolicy>(p => p.UserAccountId == userId)
            .Select(p => p.PolicyMode)
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Evaluates effective forced-2FA policy for an interactive user.
    /// Precedence: <see cref="TwoFactorPolicyModes.Exclude"/> (always false) &gt;
    /// <see cref="TwoFactorPolicyModes.Include"/> (always true) &gt;
    /// <paramref name="globalRequireTwoFactor"/>.
    /// </summary>
    public static bool IsTwoFactorRequiredForUser(bool globalRequireTwoFactor, string userPolicyMode)
    {
        if (string.Equals(userPolicyMode, TwoFactorPolicyModes.Exclude, StringComparison.Ordinal))
            return false;

        if (string.Equals(userPolicyMode, TwoFactorPolicyModes.Include, StringComparison.Ordinal))
            return true;

        return globalRequireTwoFactor;
    }

    // Version changes use a targeted update. Detaching a tracked user after staging a reset
    // would also detach its dependent UserAccountMfa and discard the pending changes.
    public static Task<UserAccount> ReadUserSnapshotAsync(IRepository repository, int userId, CancellationToken ct) =>
        repository.QueryNoTracking<UserAccount>(u => u.Id == userId).FirstOrDefaultAsync(ct);

    public static async Task<UserAccount> LoadInteractiveUserForChallengeAsync(
        IRepository repository,
        int userId,
        bool allowMustChangePassword,
        CancellationToken ct)
    {
        var user = await ReadUserSnapshotAsync(repository, userId, ct).ConfigureAwait(false);

        if (user == null || user.IsDisabled || user.IsService || user.IsSystem || (!allowMustChangePassword && user.MustChangePassword))
            throw new MfaChallengeInvalidException();

        return user;
    }

    public static async Task<UserAccount> LoadInteractiveUserForSelfAsync(IRepository repository, int userId, CancellationToken ct)
    {
        var user = await ReadUserSnapshotAsync(repository, userId, ct).ConfigureAwait(false);

        if (user == null)
            throw new UserNotFoundException(userId);

        if (user.IsDisabled || user.IsSystem || user.IsService || user.MustChangePassword)
            throw new MfaNotSupportedForAccountException();

        return user;
    }

    public static async Task<MfaAuthChallenge> ValidateActiveChallengeOrRecordIpFailureAsync(
        IMfaChallengeStore challengeStore,
        IMfaRateLimiter rateLimiter,
        string rawToken,
        string expectedPurpose,
        string clientIp,
        CancellationToken ct)
    {
        try
        {
            return await challengeStore.ValidateActiveAsync(rawToken, expectedPurpose, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MfaChallengeInvalidException or MfaChallengeExpiredException or MfaChallengeLockedException)
        {
            // Enforce and update the isolated anonymous-challenge IP bucket only on failed token lookups
            // so unauthenticated garbage-token floods behind a shared proxy cannot lock out users holding
            // genuine password-issued challenge tokens.
            await rateLimiter.EnsureAnonymousIpAllowedAsync(clientIp, ct).ConfigureAwait(false);
            await rateLimiter.RecordAnonymousIpFailureAsync(clientIp, ct).ConfigureAwait(false);
            throw;
        }
    }

    public static async Task VerifyCurrentPasswordAsync(
        PasswordHasher<UserAccount> passwordHasher,
        UserAccount user,
        string currentPassword,
        IMfaRateLimiter rateLimiter,
        IMfaClientIpResolver clientIpResolver,
        IEventService eventService,
        IUnitOfWork unitOfWork,
        CancellationToken ct)
    {
        var accountSubject = AccountSubject(user.Id);
        var clientIp = clientIpResolver.ResolveClientIp();

        await rateLimiter.EnsureAllowedAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
        await rateLimiter.AcquireAttemptAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(currentPassword) ||
            passwordHasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword) == PasswordVerificationResult.Failed)
        {
            await TryAuditAccountLockoutAsync(rateLimiter, eventService, unitOfWork, user.Id, user.UserName).ConfigureAwait(false);
            throw new UnauthorizedAccessException("Current password is incorrect");
        }

        // Password matched; refund the password-check slot so any subsequent factor check owns the single attempt.
        await rateLimiter.RefundAttemptAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
    }

    public static async Task TryAuditAccountLockoutAsync(
        IMfaRateLimiter rateLimiter,
        IEventService eventService,
        IUnitOfWork unitOfWork,
        int userId,
        string userName,
        bool preferRequestActor = false,
        IRepository repository = null)
    {
        if (rateLimiter == null || eventService == null || unitOfWork == null || userId <= 0)
            return;

        try
        {
            var blockState = await rateLimiter.GetAccountBlockStateAsync(AccountSubject(userId), CancellationToken.None).ConfigureAwait(false);
            if (blockState == null)
                return;

            var resolvedUserName = userName;
            if (string.IsNullOrEmpty(resolvedUserName) && repository != null)
            {
                var snapshot = await ReadUserSnapshotAsync(repository, userId, CancellationToken.None).ConfigureAwait(false);
                resolvedUserName = snapshot?.UserName;
            }

            await eventService.RecordAsync(new RecordEventRequest
            {
                Category = EventCategory.UserTwoFactorRateLimited,
                SpaceId = 0,
                DocumentId = userId,
                ActorUserId = userId,
                ActorUsername = resolvedUserName ?? string.Empty,
                PreferRequestActor = preferRequestActor,
                References = new DocumentEventReferences
                {
                    DocumentType = nameof(UserAccount),
                    Name = resolvedUserName ?? string.Empty,
                    DocumentId = userId,
                    Changes =
                    [
                        new DocumentFieldChange
                        {
                            Field = "ConsecutiveBlocks",
                            NewValue = blockState.ConsecutiveBlocks.ToString()
                        },
                        new DocumentFieldChange
                        {
                            Field = "BlockedUntilUtc",
                            NewValue = blockState.BlockedUntil.UtcDateTime.ToString("O")
                        }
                    ]
                }
            }, CancellationToken.None).ConfigureAwait(false);

            await unitOfWork.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to record audit event for MFA account rate-limit lockout on user {UserId}.", userId);
        }
    }

    public static async Task ThrowReservationFailureAsync(
        IMfaChallengeStore challengeStore,
        Guid challengeId,
        string expectedPurpose,
        DateTimeOffset utcNow,
        CancellationToken ct)
    {
        var latest = await challengeStore.GetByIdAsync(challengeId, ct).ConfigureAwait(false);

        if (latest == null || !string.Equals(latest.Purpose, expectedPurpose, StringComparison.Ordinal) || latest.ConsumedAt != null)
            throw new MfaChallengeInvalidException();

        if (latest.ExpiresAt <= utcNow)
            throw new MfaChallengeExpiredException();

        throw new MfaChallengeLockedException();
    }

    public static async Task SaveChangesHandlingUserConcurrencyAsync(
        IRepository repository,
        IUnitOfWork unitOfWork,
        int userId,
        CancellationToken ct)
    {
        try
        {
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            repository.ClearChangeTracker();
            throw new UserAccountConcurrentChangeException(userId);
        }
    }

    /// <summary>
    /// Enforces a single global lock order across all MFA and account transactions by locking
    /// <c>user_account</c> rows in ascending ID order (<c>FOR NO KEY UPDATE</c>) before touching
    /// <c>user_account_mfa</c>, <c>mfa_recovery_code</c>, or <c>mfa_auth_challenge</c>.
    /// </summary>
    public static async Task LockUserAccountsAsync(IRepository repository, IEnumerable<int> userIds, CancellationToken ct)
    {
        if (repository.Database == null || !repository.Database.IsRelational())
            return;

        var sortedIds = userIds
            .Where(id => id > 0)
            .Distinct()
            .OrderBy(id => id)
            .ToArray();

        if (sortedIds.Length == 0)
            return;

        await repository.Database
            .SqlQuery<int>($"SELECT id AS \"Value\" FROM user_account WHERE id = ANY({sortedIds}) ORDER BY id FOR NO KEY UPDATE")
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Atomically increments <see cref="UserAccount.SignInVersion"/> without rewriting unrelated columns
    /// (such as <see cref="UserAccount.IsDisabled"/> or <see cref="UserAccount.PasswordHash"/>) from a
    /// pre-transaction entity snapshot.
    /// </summary>
    public static async Task BumpUserSignInVersionAsync(
        IRepository repository,
        IUnitOfWork unitOfWork,
        UserAccount user,
        int actorUserId,
        DateTime nowUtc,
        CancellationToken ct,
        bool requireActiveInteractiveAccount = false,
        int? expectedSignInVersion = null)
    {
        var expectedVersion = expectedSignInVersion ?? user.SignInVersion;
        if (user.SignInVersion != expectedVersion)
            throw new UserAccountConcurrentChangeException(user.Id);

        var nextVersion = expectedVersion + 1;

        if (repository.Database != null && repository.Database.IsRelational())
        {
            var updated = requireActiveInteractiveAccount
                ? await repository.ExecuteUpdateAsync<UserAccount>(
                    u => u.Id == user.Id
                        && u.SignInVersion == expectedVersion
                        && !u.IsDisabled
                        && !u.IsService
                        && !u.IsSystem
                        && !u.MustChangePassword,
                    s => s.SetProperty(u => u.SignInVersion, nextVersion)
                        .SetProperty(u => u.LastModifiedDate, nowUtc)
                        .SetProperty(u => u.LastModifiedBy, actorUserId),
                    ct).ConfigureAwait(false)
                : await repository.ExecuteUpdateAsync<UserAccount>(
                    u => u.Id == user.Id && u.SignInVersion == expectedVersion,
                    s => s.SetProperty(u => u.SignInVersion, nextVersion)
                        .SetProperty(u => u.LastModifiedDate, nowUtc)
                        .SetProperty(u => u.LastModifiedBy, actorUserId),
                    ct).ConfigureAwait(false);

            if (updated != 1)
                throw new UserAccountConcurrentChangeException(user.Id);

            user.SignInVersion = nextVersion;
            user.LastModifiedDate = nowUtc;
            return;
        }

        user.SignInVersion = nextVersion;
        user.LastModifiedDate = nowUtc;
        await repository.UpdateAsync(user, ct).ConfigureAwait(false);
        await SaveChangesHandlingUserConcurrencyAsync(repository, unitOfWork, user.Id, ct).ConfigureAwait(false);
    }

    public static async Task CompletePasswordChangeOnUserAsync(
        IRepository repository,
        IUnitOfWork unitOfWork,
        UserAccount user,
        string newPasswordHash,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var expectedVersion = user.SignInVersion;
        var nextVersion = expectedVersion + 1;

        if (repository.Database != null && repository.Database.IsRelational())
        {
            var updated = await repository.ExecuteUpdateAsync<UserAccount>(
                u => u.Id == user.Id
                    && u.SignInVersion == expectedVersion
                    && u.MustChangePassword
                    && !u.IsDisabled
                    && !u.IsService
                    && !u.IsSystem,
                s => s.SetProperty(u => u.PasswordHash, newPasswordHash)
                    .SetProperty(u => u.MustChangePassword, false)
                    .SetProperty(u => u.SignInVersion, nextVersion)
                    .SetProperty(u => u.LastModifiedDate, nowUtc)
                    .SetProperty(u => u.LastModifiedBy, user.Id),
                ct).ConfigureAwait(false);

            if (updated != 1)
            {
                var latest = await repository.QueryNoTracking<UserAccount>(u => u.Id == user.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                if (latest == null || latest.IsDisabled || latest.IsService || latest.IsSystem || !latest.MustChangePassword)
                    throw new MfaChallengeInvalidException();

                throw new UserAccountConcurrentChangeException(user.Id);
            }

            user.PasswordHash = newPasswordHash;
            user.MustChangePassword = false;
            user.SignInVersion = nextVersion;
            user.LastModifiedDate = nowUtc;
            return;
        }

        user.PasswordHash = newPasswordHash;
        user.MustChangePassword = false;
        user.SignInVersion = nextVersion;
        user.LastModifiedDate = nowUtc;
        await repository.UpdateAsync(user, ct).ConfigureAwait(false);
        await SaveChangesHandlingUserConcurrencyAsync(repository, unitOfWork, user.Id, ct).ConfigureAwait(false);
    }

    public static Task ExecuteInTransactionAsync(IRepository repository, Func<Task> action, CancellationToken ct) =>
        ExecuteInTransactionAsync(repository, async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        }, ct);

    public static async Task<T> ExecuteInTransactionAsync<T>(IRepository repository, Func<Task<T>> action, CancellationToken ct)
    {
        if (repository.Database == null || repository.Database.CurrentTransaction != null)
            return await action().ConfigureAwait(false);

        await using var transaction = await repository.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await action().ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }
        catch
        {
            // SaveChanges may have accepted state that the transaction will roll back.
            repository.ClearChangeTracker();
            throw;
        }
    }
}
