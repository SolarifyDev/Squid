using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Events;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class MfaFactorVerificationService(
    IRepository repository,
    ITwoFactorFactorProviderRegistry providerRegistry,
    IMfaSecretProtector secretProtector,
    IMfaRateLimiter rateLimiter,
    IMfaClientIpResolver clientIpResolver,
    TimeProvider time = null,
    IEventService eventService = null,
    IUnitOfWork unitOfWork = null) : IMfaFactorVerificationService
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public Task ExecuteWithVerifiedActiveFactorAsync(
        int userId,
        string code,
        Func<CancellationToken, Task> action,
        CancellationToken ct = default)
        => ExecuteWithVerifiedActiveFactorAsync(userId, code, additionalLockUserIds: null, action, ct);

    public async Task ExecuteWithVerifiedActiveFactorAsync(
        int userId,
        string code,
        IReadOnlyCollection<int> additionalLockUserIds,
        Func<CancellationToken, Task> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        await ExecuteWithVerifiedActiveFactorAsync(userId, code, additionalLockUserIds, async token =>
        {
            await action(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    public Task<T> ExecuteWithVerifiedActiveFactorAsync<T>(
        int userId,
        string code,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default)
        => ExecuteWithVerifiedActiveFactorAsync(userId, code, additionalLockUserIds: null, action, ct);

    public async Task<T> ExecuteWithVerifiedActiveFactorAsync<T>(
        int userId,
        string code,
        IReadOnlyCollection<int> additionalLockUserIds,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        var accountSubject = MfaServiceSupport.AccountSubject(userId);
        var clientIp = clientIpResolver.ResolveClientIp();

        await rateLimiter.EnsureAllowedAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        var mfa = await MfaServiceSupport.ReadUserMfaNoTrackingAsync(repository, userId, ct).ConfigureAwait(false);

        if (mfa == null || mfa.EnabledAt == null || string.IsNullOrWhiteSpace(mfa.SecretCiphertext))
            throw new MfaNotEnrolledException();

        // Atomically reserve an attempt slot before decryption/verification to prevent concurrent burst bypasses.
        await rateLimiter.AcquireAttemptAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

        try
        {
            var now = _time.GetUtcNow();
            var rawSecret = secretProtector.Unprotect(mfa.SecretCiphertext, userId);
            var provider = providerRegistry.GetRequired(mfa.FactorType);
            var result = MfaServiceSupport.VerifyCode(provider, rawSecret, code, now, mfa.LastAcceptedTimestep);

            if (!result.IsValid)
                throw new MfaVerificationFailedException();

            var lockUserIds = BuildLockUserIds(userId, additionalLockUserIds);

            return await MfaServiceSupport.ExecuteInTransactionAsync(repository, async () =>
            {
                await MfaServiceSupport.LockUserAccountsAsync(repository, lockUserIds, ct).ConfigureAwait(false);

                var factorSnapshotMatches = await MfaServiceSupport.TryConfirmFactorSnapshotAsync(
                    repository, userId, mfa.FactorType, mfa.SecretCiphertext, result.MatchedTimestep, now, ct).ConfigureAwait(false);

                if (!factorSnapshotMatches)
                    throw new MfaVerificationFailedException();

                var outcome = await action(ct).ConfigureAwait(false);

                await rateLimiter.ReleaseSuccessAsync(accountSubject, clientIp, ct).ConfigureAwait(false);

                return outcome;
            }, ct).ConfigureAwait(false);
        }
        catch (MfaVerificationFailedException)
        {
            if (eventService != null && unitOfWork != null)
            {
                var userSnapshot = await MfaServiceSupport.ReadUserSnapshotAsync(repository, userId, CancellationToken.None).ConfigureAwait(false);
                await MfaServiceSupport.TryAuditAccountLockoutAsync(rateLimiter, eventService, unitOfWork, userId, userSnapshot?.UserName).ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception)
        {
            await MfaServiceSupport.TryRefundAttemptOnNonVerificationErrorAsync(rateLimiter, accountSubject, clientIp).ConfigureAwait(false);
            throw;
        }
    }

    private static IEnumerable<int> BuildLockUserIds(int userId, IReadOnlyCollection<int> additionalLockUserIds)
    {
        if (additionalLockUserIds == null || additionalLockUserIds.Count == 0)
            return [userId];

        var ids = new int[additionalLockUserIds.Count + 1];
        ids[0] = userId;
        var index = 1;
        foreach (var id in additionalLockUserIds)
            ids[index++] = id;

        return ids;
    }
}
