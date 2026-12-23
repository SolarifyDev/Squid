using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class MfaFactorVerificationService(
    IRepository repository,
    ITwoFactorFactorProviderRegistry providerRegistry,
    IMfaSecretProtector secretProtector,
    IMfaRateLimiter rateLimiter,
    IMfaClientIpResolver clientIpResolver,
    TimeProvider time = null) : IMfaFactorVerificationService
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public Task VerifyActiveFactorForSensitiveActionAsync(int userId, string code, CancellationToken ct = default) =>
        ExecuteWithVerifiedActiveFactorAsync(userId, code, _ => Task.CompletedTask, ct);

    public async Task ExecuteWithVerifiedActiveFactorAsync(
        int userId,
        string code,
        Func<CancellationToken, Task> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        await ExecuteWithVerifiedActiveFactorAsync(userId, code, async token =>
        {
            await action(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    public async Task<T> ExecuteWithVerifiedActiveFactorAsync<T>(
        int userId,
        string code,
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

        var now = _time.GetUtcNow();
        var rawSecret = secretProtector.Unprotect(mfa.SecretCiphertext, userId);
        var provider = providerRegistry.GetRequired(mfa.FactorType);
        var result = MfaServiceSupport.VerifyCode(provider, rawSecret, code, now, mfa.LastAcceptedTimestep);

        if (!result.IsValid)
        {
            // Record failure outside any DB transaction so it is never rolled back.
            await rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new MfaVerificationFailedException();
        }

        try
        {
            return await MfaServiceSupport.ExecuteInTransactionAsync(repository, async () =>
            {
                if (result.MatchedTimestep.HasValue)
                {
                    var matchedTimestep = result.MatchedTimestep.Value;

                    var rows = await repository.ExecuteUpdateAsync<UserAccountMfa>(
                        m => m.UserAccountId == userId
                            && m.EnabledAt != null
                            && (m.LastAcceptedTimestep == null || m.LastAcceptedTimestep < matchedTimestep),
                        s => s.SetProperty(m => m.LastAcceptedTimestep, matchedTimestep).SetProperty(m => m.UpdatedAt, now),
                        ct).ConfigureAwait(false);

                    if (rows != 1)
                        throw new MfaTimestepReplayDetectedException();
                }

                var outcome = await action(ct).ConfigureAwait(false);

                await rateLimiter.ResetAccountAsync(accountSubject, ct).ConfigureAwait(false);

                return outcome;
            }, ct).ConfigureAwait(false);
        }
        catch (MfaTimestepReplayDetectedException)
        {
            await rateLimiter.RecordFailureAsync(accountSubject, clientIp, ct).ConfigureAwait(false);
            throw new MfaVerificationFailedException();
        }
    }

    private sealed class MfaTimestepReplayDetectedException : Exception;
}
