using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Message.Models.Account;

namespace Squid.Core.Services.Authentication.TwoFactor;

internal static class MfaServiceSupport
{
    public static string AccountSubject(int userId) => $"user:{userId}";

    public static DateTimeOffset PendingEnrollmentCutoff(TwoFactorAuthenticationSetting setting, DateTimeOffset now) =>
        now.AddSeconds(-setting.ChallengeLifetimeSeconds);

    public static DateTimeOffset PendingEnrollmentReuseCutoff(TwoFactorAuthenticationSetting setting, DateTimeOffset now) =>
        now.AddSeconds(-Math.Max(1, setting.ChallengeLifetimeSeconds / 2));

    public static async Task<bool> TryAdvanceReplayTimestepAsync(
        IRepository repository,
        int userId,
        long matchedTimestep,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var rows = await repository.ExecuteUpdateAsync<UserAccountMfa>(
            m => m.UserAccountId == userId
                && m.EnabledAt != null
                && (m.LastAcceptedTimestep == null || m.LastAcceptedTimestep < matchedTimestep),
            s => s.SetProperty(m => m.LastAcceptedTimestep, matchedTimestep).SetProperty(m => m.UpdatedAt, now),
            ct).ConfigureAwait(false);

        return rows == 1;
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

    public static void ClearMfaEnrollment(UserAccountMfa mfa, DateTimeOffset now)
    {
        mfa.SecretCiphertext = null;
        mfa.PendingSecretCiphertext = null;
        mfa.EnabledAt = null;
        mfa.LastAcceptedTimestep = null;
        mfa.UpdatedAt = now;
    }

    public static UserAccountDto ToDto(UserAccount user) => new()
    {
        Id = user.Id,
        UserName = user.UserName,
        DisplayName = user.DisplayName,
        IsSystem = user.IsSystem,
        IsDisabled = user.IsDisabled,
        IsService = user.IsService,
        CreatedDate = user.CreatedDate
    };

    public static Task<UserAccountMfa> ReadUserMfaNoTrackingAsync(IRepository repository, int userId, CancellationToken ct) =>
        repository.QueryNoTracking<UserAccountMfa>(m => m.UserAccountId == userId).FirstOrDefaultAsync(ct);

    public static Task<UserAccountMfa> FindUserMfaAsync(IRepository repository, int userId, CancellationToken ct) =>
        repository.FirstOrDefaultAsync<UserAccountMfa>(m => m.UserAccountId == userId, ct);

    public static Task<AuthenticationSettings> ReadAuthenticationSettingsAsync(IRepository repository, CancellationToken ct) =>
        repository.QueryNoTracking<AuthenticationSettings>(s => s.Id == AuthenticationSettings.SingletonId).FirstOrDefaultAsync(ct);

    public static async Task<UserAccount> LoadInteractiveUserForChallengeAsync(
        IRepository repository,
        int userId,
        bool allowMustChangePassword,
        CancellationToken ct)
    {
        var user = await repository.FirstOrDefaultAsync<UserAccount>(u => u.Id == userId, ct).ConfigureAwait(false);

        if (user == null || user.IsDisabled || user.IsService || user.IsSystem || (!allowMustChangePassword && user.MustChangePassword))
            throw new MfaChallengeInvalidException();

        return user;
    }

    public static async Task<UserAccount> LoadInteractiveUserForSelfAsync(IRepository repository, int userId, CancellationToken ct)
    {
        var user = await repository.FirstOrDefaultAsync<UserAccount>(u => u.Id == userId, ct).ConfigureAwait(false);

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
            await rateLimiter.RecordFailureAsync(null, clientIp, ct).ConfigureAwait(false);
            throw;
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
