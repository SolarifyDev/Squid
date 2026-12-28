using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Settings.Authentication;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class MfaChallengeStore(
    IRepository repository,
    IUnitOfWork unitOfWork,
    TwoFactorAuthenticationSetting setting,
    TimeProvider time = null) : IMfaChallengeStore
{
    private const int TokenByteLength = 32;

    private readonly IRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly IUnitOfWork _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
    private readonly TwoFactorAuthenticationSetting _setting = setting ?? throw new ArgumentNullException(nameof(setting));
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public Task<IssuedMfaChallenge> CreateAsync(int userId, string purpose, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(purpose))
            throw new ArgumentException("Challenge purpose is required.", nameof(purpose));

        return MfaServiceSupport.ExecuteInTransactionAsync(_repository, async () =>
        {
            // Even when no challenge exists yet, two sign-ins must agree on a single successor.
            await MfaServiceSupport.LockUserAccountsAsync(_repository, [userId], ct).ConfigureAwait(false);
            return await ReplaceChallengeAsync(userId, purpose, ct).ConfigureAwait(false);
        }, ct);
    }

    private async Task<IssuedMfaChallenge> ReplaceChallengeAsync(int userId, string purpose, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var expiresAt = now.AddSeconds(_setting.ChallengeLifetimeSeconds);
        var rawToken = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(TokenByteLength));
        var tokenHash = HashToken(rawToken);

        // Supersede any existing unconsumed challenge of the same purpose so parallel login attempts
        // cannot stockpile challenges to multiply per-challenge guess budgets.
        await _repository.ExecuteUpdateAsync<MfaAuthChallenge>(
            c => c.UserAccountId == userId && c.Purpose == purpose && c.ConsumedAt == null,
            s => s.SetProperty(c => c.ConsumedAt, now),
            ct).ConfigureAwait(false);

        var challenge = new MfaAuthChallenge
        {
            Id = Guid.NewGuid(),
            UserAccountId = userId,
            TokenHash = tokenHash,
            Purpose = purpose,
            ExpiresAt = expiresAt,
            FailedAttempts = 0,
            ConsumedAt = null,
            CreatedAt = now
        };

        await _repository.InsertAsync(challenge, ct).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        return new IssuedMfaChallenge(challenge.Id, rawToken, expiresAt);
    }

    public async Task<MfaAuthChallenge> ValidateActiveAsync(string rawToken, string expectedPurpose, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            throw new MfaChallengeInvalidException();

        var tokenHash = HashToken(rawToken.Trim());

        var challenge = await _repository
            .QueryNoTracking<MfaAuthChallenge>(c => c.TokenHash == tokenHash)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (challenge == null || !string.Equals(challenge.Purpose, expectedPurpose, StringComparison.Ordinal) || challenge.ConsumedAt != null)
            throw new MfaChallengeInvalidException();

        var now = _time.GetUtcNow();

        if (challenge.ExpiresAt <= now)
            throw new MfaChallengeExpiredException();

        if (challenge.FailedAttempts >= _setting.MaxChallengeAttempts)
            throw new MfaChallengeLockedException();

        return challenge;
    }

    public Task<MfaAuthChallenge> GetByIdAsync(Guid challengeId, CancellationToken ct = default) =>
        _repository.QueryNoTracking<MfaAuthChallenge>(c => c.Id == challengeId).FirstOrDefaultAsync(ct);

    public async Task<bool> TryReserveAttemptAsync(Guid challengeId, string expectedPurpose, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var maxAttempts = _setting.MaxChallengeAttempts;

        var rows = await _repository.ExecuteUpdateAsync<MfaAuthChallenge>(
            c => c.Id == challengeId
                 && c.Purpose == expectedPurpose
                 && c.ConsumedAt == null
                 && c.ExpiresAt > now
                 && c.FailedAttempts < maxAttempts,
            s => s.SetProperty(c => c.FailedAttempts, c => c.FailedAttempts + 1),
            ct).ConfigureAwait(false);

        return rows == 1;
    }

    public async Task<bool> TryConsumeAsync(Guid challengeId, string expectedPurpose, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var maxAttempts = _setting.MaxChallengeAttempts;

        var rows = await _repository.ExecuteUpdateAsync<MfaAuthChallenge>(
            c => c.Id == challengeId
                 && c.Purpose == expectedPurpose
                 && c.ConsumedAt == null
                 && c.ExpiresAt > now
                 && c.FailedAttempts <= maxAttempts,
            s => s.SetProperty(c => c.ConsumedAt, now),
            ct).ConfigureAwait(false);

        return rows == 1;
    }

    public async Task RevokeUserChallengesAsync(int userId, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();

        await _repository.ExecuteUpdateAsync<MfaAuthChallenge>(
            c => c.UserAccountId == userId && c.ConsumedAt == null,
            s => s.SetProperty(c => c.ConsumedAt, now),
            ct).ConfigureAwait(false);
    }

    public async Task<int> PurgeExpiredAsync(CancellationToken ct = default)
    {
        var cutoff = _time.GetUtcNow();

        if (_repository.Database == null || !_repository.Database.IsRelational())
        {
            return await _repository.ExecuteDeleteAsync<MfaAuthChallenge>(
                c => c.ExpiresAt <= cutoff || (c.ConsumedAt != null && c.ConsumedAt <= cutoff),
                ct).ConfigureAwait(false);
        }

        // Run two separate indexed batched deletes instead of an OR across expires_at and consumed_at
        // so PostgreSQL uses ix_mfa_auth_challenge_expires_at and ix_mfa_auth_challenge_consumed_at.
        var totalDeleted = 0;

        for (var batch = 0; batch < MfaServiceSupport.MaxPurgeBatches; batch++)
        {
            var deleted = await _repository.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM mfa_auth_challenge
                WHERE ctid IN (
                    SELECT ctid FROM mfa_auth_challenge
                    WHERE expires_at <= {cutoff}
                    LIMIT {MfaServiceSupport.PurgeBatchSize}
                )
                """, ct).ConfigureAwait(false);

            totalDeleted += deleted;

            if (deleted < MfaServiceSupport.PurgeBatchSize)
                break;
        }

        for (var batch = 0; batch < MfaServiceSupport.MaxPurgeBatches; batch++)
        {
            var deleted = await _repository.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM mfa_auth_challenge
                WHERE ctid IN (
                    SELECT ctid FROM mfa_auth_challenge
                    WHERE consumed_at IS NOT NULL AND consumed_at <= {cutoff}
                    LIMIT {MfaServiceSupport.PurgeBatchSize}
                )
                """, ct).ConfigureAwait(false);

            totalDeleted += deleted;

            if (deleted < MfaServiceSupport.PurgeBatchSize)
                break;
        }

        return totalDeleted;
    }

    internal static string HashToken(string rawToken)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
        return Convert.ToHexStringLower(hash);
    }
}
