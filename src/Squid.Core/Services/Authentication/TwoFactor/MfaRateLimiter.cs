using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Message.Constants;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class MfaRateLimitKeyProvider : IMfaRateLimitKeyProvider
{
    private const string RateLimitKeyPurpose = "squid.mfa.rate-limit.v1";

    private readonly Lazy<byte[]> _hmacKey;

    public MfaRateLimitKeyProvider(IConfiguration configuration = null)
    {
        _hmacKey = new Lazy<byte[]>(() => DeriveHmacKey(configuration), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public byte[] GetKey() => _hmacKey.Value;

    private static byte[] DeriveHmacKey(IConfiguration configuration)
    {
        var jwtKey = configuration != null ? new JwtSymmetricKeySetting(configuration).Value : null;
        if (string.IsNullOrWhiteSpace(jwtKey))
            throw new InvalidOperationException("Authentication:Jwt:SymmetricKey must be configured to derive the MFA rate-limit HMAC key.");

        return JwtDerivedKey.Derive(jwtKey, RateLimitKeyPurpose);
    }
}

public sealed class MfaRateLimiter : IMfaRateLimiter
{
    private readonly IRepository _repository;
    private readonly TwoFactorAuthenticationSetting _setting;
    private readonly IMfaRateLimitKeyProvider _keyProvider;
    private readonly TimeProvider _time;

    public MfaRateLimiter(
        IRepository repository,
        TwoFactorAuthenticationSetting setting,
        IMfaRateLimitKeyProvider keyProvider,
        TimeProvider time = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _setting = setting ?? throw new ArgumentNullException(nameof(setting));
        _keyProvider = keyProvider ?? throw new ArgumentNullException(nameof(keyProvider));
        _time = time ?? TimeProvider.System;
    }

    public async Task EnsureAllowedAsync(string accountSubject, string clientIp, CancellationToken ct = default)
    {
        var accountHash = string.IsNullOrWhiteSpace(accountSubject)
            ? null
            : ComputeSubjectHash(MfaRateLimitScopes.Account, accountSubject);

        var ipHash = string.IsNullOrWhiteSpace(clientIp)
            ? null
            : ComputeSubjectHash(MfaRateLimitScopes.Ip, clientIp);

        if (accountHash == null && ipHash == null)
            return;

        var now = _time.GetUtcNow();
        DateTimeOffset? maxBlockedUntil = null;

        if (accountHash != null && ipHash != null)
        {
            var blockedTimes = await _repository
                .QueryNoTracking<MfaRateLimit>(r =>
                    (r.Scope == MfaRateLimitScopes.Account && r.SubjectHash == accountHash)
                    || (r.Scope == MfaRateLimitScopes.Ip && r.SubjectHash == ipHash))
                .Select(r => r.BlockedUntil)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var blockedUntil in blockedTimes)
            {
                if (blockedUntil.HasValue && (!maxBlockedUntil.HasValue || blockedUntil.Value > maxBlockedUntil.Value))
                    maxBlockedUntil = blockedUntil.Value;
            }
        }
        else if (accountHash != null)
        {
            maxBlockedUntil = await _repository
                .QueryNoTracking<MfaRateLimit>(r => r.Scope == MfaRateLimitScopes.Account && r.SubjectHash == accountHash)
                .Select(r => r.BlockedUntil)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }
        else
        {
            maxBlockedUntil = await _repository
                .QueryNoTracking<MfaRateLimit>(r => r.Scope == MfaRateLimitScopes.Ip && r.SubjectHash == ipHash)
                .Select(r => r.BlockedUntil)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        if (maxBlockedUntil.HasValue && maxBlockedUntil.Value > now)
        {
            var retryAfter = Math.Max(1, (int)Math.Ceiling((maxBlockedUntil.Value - now).TotalSeconds));
            throw new MfaRateLimitedException(retryAfter);
        }
    }

    public async Task EnsureAnonymousIpAllowedAsync(string clientIp, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(clientIp))
            return;

        var ipHash = ComputeSubjectHash(MfaRateLimitScopes.AnonymousIp, clientIp);
        var now = _time.GetUtcNow();

        var blockedUntil = await _repository
            .QueryNoTracking<MfaRateLimit>(r => r.Scope == MfaRateLimitScopes.AnonymousIp && r.SubjectHash == ipHash)
            .Select(r => r.BlockedUntil)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (blockedUntil.HasValue && blockedUntil.Value > now)
        {
            var retryAfter = Math.Max(1, (int)Math.Ceiling((blockedUntil.Value - now).TotalSeconds));
            throw new MfaRateLimitedException(retryAfter);
        }
    }

    public async Task RecordAnonymousIpFailureAsync(string clientIp, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(clientIp))
            return;

        var now = _time.GetUtcNow();
        var windowCutoff = now.AddSeconds(-_setting.RateLimitWindowSeconds);
        var backoffDecayCutoff = now.AddSeconds(-TwoFactorAuthenticationSetting.RateLimitBackoffDecaySeconds);

        await IncrementBucketAsync(
            MfaRateLimitScopes.AnonymousIp,
            clientIp,
            _setting.RateLimitMaxIpAttempts,
            now,
            windowCutoff,
            backoffDecayCutoff,
            _setting.RateLimitBlockSeconds,
            _setting.RateLimitBlockSeconds,
            ct).ConfigureAwait(false);
    }

    public async Task<MfaAccountBlockState> GetAccountBlockStateAsync(string accountSubject, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accountSubject))
            return null;

        var accountHash = ComputeSubjectHash(MfaRateLimitScopes.Account, accountSubject);
        var now = _time.GetUtcNow();

        var row = await _repository
            .QueryNoTracking<MfaRateLimit>(r => r.Scope == MfaRateLimitScopes.Account && r.SubjectHash == accountHash)
            .Select(r => new { r.BlockedUntil, r.ConsecutiveBlocks })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (row?.BlockedUntil == null || row.BlockedUntil.Value <= now)
            return null;

        return new MfaAccountBlockState(row.BlockedUntil.Value, Math.Max(1, row.ConsecutiveBlocks));
    }

    public async Task AcquireAttemptAsync(string accountSubject, string clientIp, CancellationToken ct = default)
    {
        var hasAccount = !string.IsNullOrWhiteSpace(accountSubject);
        var hasIp = !string.IsNullOrWhiteSpace(clientIp);

        if (!hasAccount && !hasIp)
            return;

        var now = _time.GetUtcNow();
        var windowCutoff = now.AddSeconds(-_setting.RateLimitWindowSeconds);
        var backoffDecayCutoff = now.AddSeconds(-TwoFactorAuthenticationSetting.RateLimitBackoffDecaySeconds);
        var accountMaxBackoffSeconds = Math.Max(_setting.RateLimitBlockSeconds, TwoFactorAuthenticationSetting.MaxRateLimitBackoffSeconds);

        if (hasIp)
        {
            await AcquireBucketAsync(
                MfaRateLimitScopes.Ip,
                clientIp,
                _setting.RateLimitMaxIpAttempts,
                now,
                windowCutoff,
                backoffDecayCutoff,
                _setting.RateLimitBlockSeconds,
                _setting.RateLimitBlockSeconds,
                ct).ConfigureAwait(false);
        }

        if (hasAccount)
        {
            try
            {
                await AcquireBucketAsync(
                    MfaRateLimitScopes.Account,
                    accountSubject,
                    _setting.RateLimitMaxAccountAttempts,
                    now,
                    windowCutoff,
                    backoffDecayCutoff,
                    _setting.RateLimitBlockSeconds,
                    accountMaxBackoffSeconds,
                    ct).ConfigureAwait(false);
            }
            catch (MfaRateLimitedException) when (hasIp)
            {
                await RefundBucketAsync(MfaRateLimitScopes.Ip, clientIp, _setting.RateLimitMaxIpAttempts, now, ct).ConfigureAwait(false);
                throw;
            }
        }
    }

    public async Task RefundAttemptAsync(string accountSubject, string clientIp, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();

        if (!string.IsNullOrWhiteSpace(accountSubject))
            await RefundBucketAsync(MfaRateLimitScopes.Account, accountSubject, _setting.RateLimitMaxAccountAttempts, now, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(clientIp))
            await RefundBucketAsync(MfaRateLimitScopes.Ip, clientIp, _setting.RateLimitMaxIpAttempts, now, ct).ConfigureAwait(false);
    }

    public async Task ReleaseSuccessAsync(string accountSubject, string clientIp, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(accountSubject))
            await ResetAccountAsync(accountSubject, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(clientIp))
            await RefundBucketAsync(MfaRateLimitScopes.Ip, clientIp, _setting.RateLimitMaxIpAttempts, _time.GetUtcNow(), ct).ConfigureAwait(false);
    }

    public async Task RecordFailureAsync(string accountSubject, string clientIp, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var windowCutoff = now.AddSeconds(-_setting.RateLimitWindowSeconds);
        var backoffDecayCutoff = now.AddSeconds(-TwoFactorAuthenticationSetting.RateLimitBackoffDecaySeconds);
        var accountMaxBackoffSeconds = Math.Max(_setting.RateLimitBlockSeconds, TwoFactorAuthenticationSetting.MaxRateLimitBackoffSeconds);

        if (!string.IsNullOrWhiteSpace(accountSubject))
        {
            await IncrementBucketAsync(
                MfaRateLimitScopes.Account,
                accountSubject,
                _setting.RateLimitMaxAccountAttempts,
                now,
                windowCutoff,
                backoffDecayCutoff,
                _setting.RateLimitBlockSeconds,
                accountMaxBackoffSeconds,
                ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(clientIp))
        {
            await IncrementBucketAsync(
                MfaRateLimitScopes.Ip,
                clientIp,
                _setting.RateLimitMaxIpAttempts,
                now,
                windowCutoff,
                backoffDecayCutoff,
                _setting.RateLimitBlockSeconds,
                _setting.RateLimitBlockSeconds,
                ct).ConfigureAwait(false);
        }
    }

    public async Task ResetAccountAsync(string accountSubject, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accountSubject))
            return;

        var subjectHash = ComputeSubjectHash(MfaRateLimitScopes.Account, accountSubject);

        await _repository.ExecuteDeleteAsync<MfaRateLimit>(
            r => r.Scope == MfaRateLimitScopes.Account && r.SubjectHash == subjectHash,
            ct).ConfigureAwait(false);
    }

    public async Task<int> PurgeExpiredAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var cutoff = now.AddSeconds(-_setting.RateLimitWindowSeconds);
        var backoffDecayCutoff = now.AddSeconds(-TwoFactorAuthenticationSetting.RateLimitBackoffDecaySeconds);

        if (_repository.Database == null || !_repository.Database.IsRelational())
        {
            return await _repository.ExecuteDeleteAsync<MfaRateLimit>(
                r => (r.BlockedUntil == null || r.BlockedUntil <= now)
                    && ((r.Scope != MfaRateLimitScopes.Account && r.WindowStartedAt <= cutoff)
                        || (r.Scope == MfaRateLimitScopes.Account
                            && r.WindowStartedAt <= backoffDecayCutoff
                            && (r.BlockedUntil == null || r.BlockedUntil <= backoffDecayCutoff))),
                ct).ConfigureAwait(false);
        }

        var totalDeleted = 0;
        for (var batch = 0; batch < MfaServiceSupport.MaxPurgeBatches; batch++)
        {
            var deleted = await _repository.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM mfa_rate_limit
                WHERE ctid IN (
                    SELECT ctid FROM mfa_rate_limit
                    WHERE (blocked_until IS NULL OR blocked_until <= {now})
                      AND (
                          (scope <> {MfaRateLimitScopes.Account} AND window_started_at <= {cutoff})
                          OR (
                              scope = {MfaRateLimitScopes.Account}
                              AND window_started_at <= {backoffDecayCutoff}
                              AND (blocked_until IS NULL OR blocked_until <= {backoffDecayCutoff})
                          )
                      )
                    LIMIT {MfaServiceSupport.PurgeBatchSize}
                )
                """, ct).ConfigureAwait(false);

            totalDeleted += deleted;

            if (deleted < MfaServiceSupport.PurgeBatchSize)
                break;
        }

        return totalDeleted;
    }

    internal string ComputeSubjectHash(string scope, string subject)
    {
        var isIpScope = string.Equals(scope, MfaRateLimitScopes.Ip, StringComparison.Ordinal)
            || string.Equals(scope, MfaRateLimitScopes.AnonymousIp, StringComparison.Ordinal);
        var normalized = isIpScope
            ? NormalizeIpSubject(subject)
            : subject.Trim().ToLowerInvariant();
        var payload = Encoding.UTF8.GetBytes($"{scope}:{normalized}");
        var mac = HMACSHA256.HashData(_keyProvider.GetKey(), payload);
        return Convert.ToHexStringLower(mac);
    }

    internal static string NormalizeIpSubject(string rawIp)
    {
        var trimmed = rawIp.Trim();

        if (!IPAddress.TryParse(trimmed, out var parsed))
            return trimmed.ToLowerInvariant();

        if (parsed.IsIPv4MappedToIPv6)
            parsed = parsed.MapToIPv4();

        if (parsed.AddressFamily != AddressFamily.InterNetworkV6)
            return parsed.ToString();

        // Bucket IPv6 addresses by /64 network prefix so rotating host bits within a standard
        // /64 allocation cannot bypass IP rate limits or flood mfa_rate_limit with rows.
        Span<byte> bytes = stackalloc byte[16];
        parsed.TryWriteBytes(bytes, out _);
        bytes[8..].Clear();
        return $"{new IPAddress(bytes)}/64";
    }

    private async Task AcquireBucketAsync(
        string scope,
        string subject,
        int maxAttempts,
        DateTimeOffset now,
        DateTimeOffset windowCutoff,
        DateTimeOffset backoffDecayCutoff,
        int baseBlockSeconds,
        int maxBackoffSeconds,
        CancellationToken ct)
    {
        var affected = await IncrementBucketAsync(
            scope,
            subject,
            maxAttempts,
            now,
            windowCutoff,
            backoffDecayCutoff,
            baseBlockSeconds,
            maxBackoffSeconds,
            ct).ConfigureAwait(false);
        if (affected == 1)
            return;

        // Admission is decided by the write. This read only sets Retry-After, and a simultaneous
        // refund or account reset can make the bucket available again before we read it.
        var subjectHash = ComputeSubjectHash(scope, subject);
        var blockedUntil = await _repository.QueryNoTracking<MfaRateLimit>(r => r.Scope == scope && r.SubjectHash == subjectHash)
            .Select(r => r.BlockedUntil)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        throw new MfaRateLimitedException(Math.Max(1, (int)Math.Ceiling(((blockedUntil ?? now) - now).TotalSeconds)));
    }

    private async Task RefundBucketAsync(
        string scope,
        string subject,
        int maxAttempts,
        DateTimeOffset now,
        CancellationToken ct)
    {
        EnsureRelationalDatabase();
        var subjectHash = ComputeSubjectHash(scope, subject);

        await _repository.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE mfa_rate_limit
            SET attempts = GREATEST(0, attempts - 1),
                consecutive_blocks = CASE
                    WHEN blocked_until IS NOT NULL AND GREATEST(0, attempts - 1) < {maxAttempts}
                        THEN GREATEST(0, consecutive_blocks - 1)
                    ELSE consecutive_blocks
                END,
                blocked_until = CASE
                    WHEN GREATEST(0, attempts - 1) < {maxAttempts} THEN NULL
                    ELSE blocked_until
                END
            WHERE scope = {scope}
              AND subject_hash = {subjectHash}
              AND (blocked_until IS NULL OR blocked_until > {now})
            """, ct).ConfigureAwait(false);
    }

    // A blocked bucket affects zero rows. A rejected request must never consume another
    // reservation, otherwise a successful verification cannot release its slot.
    // For account buckets, failures accumulate across short windows (preventing slow-rate guessing)
    // and consecutive lockouts double the block duration up to maxBackoffSeconds until a successful
    // verification, an administrator reset, or 24h of inactivity clears the history.
    private Task<int> IncrementBucketAsync(
        string scope,
        string subject,
        int maxAttempts,
        DateTimeOffset now,
        DateTimeOffset windowCutoff,
        DateTimeOffset backoffDecayCutoff,
        int baseBlockSeconds,
        int maxBackoffSeconds,
        CancellationToken ct)
    {
        EnsureRelationalDatabase();
        var subjectHash = ComputeSubjectHash(scope, subject);
        var initialBlockUntil = now.AddSeconds(baseBlockSeconds);
        var isAccountScope = string.Equals(scope, MfaRateLimitScopes.Account, StringComparison.Ordinal);

        if (isAccountScope)
        {
            return _repository.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO mfa_rate_limit AS bucket (scope, subject_hash, window_started_at, attempts, blocked_until, consecutive_blocks)
                VALUES (
                    {scope},
                    {subjectHash},
                    {now},
                    1,
                    CASE WHEN 1 >= {maxAttempts} THEN {initialBlockUntil} ELSE NULL END,
                    CASE WHEN 1 >= {maxAttempts} THEN 1 ELSE 0 END
                )
                ON CONFLICT (scope, subject_hash) DO UPDATE SET
                    window_started_at = {now},
                    attempts = CASE
                        WHEN bucket.blocked_until IS NOT NULL
                          OR (bucket.window_started_at <= {backoffDecayCutoff} AND (bucket.blocked_until IS NULL OR bucket.blocked_until <= {backoffDecayCutoff}))
                            THEN 1
                        ELSE bucket.attempts + 1
                    END,
                    consecutive_blocks = CASE
                        WHEN (CASE
                                WHEN bucket.blocked_until IS NOT NULL
                                  OR (bucket.window_started_at <= {backoffDecayCutoff} AND (bucket.blocked_until IS NULL OR bucket.blocked_until <= {backoffDecayCutoff}))
                                    THEN 1
                                ELSE bucket.attempts + 1
                              END) >= {maxAttempts}
                            THEN (CASE WHEN bucket.window_started_at <= {backoffDecayCutoff} AND (bucket.blocked_until IS NULL OR bucket.blocked_until <= {backoffDecayCutoff}) THEN 0 ELSE bucket.consecutive_blocks END) + 1
                        WHEN bucket.window_started_at <= {backoffDecayCutoff} AND (bucket.blocked_until IS NULL OR bucket.blocked_until <= {backoffDecayCutoff})
                            THEN 0
                        ELSE bucket.consecutive_blocks
                    END,
                    blocked_until = CASE
                        WHEN (CASE
                                WHEN bucket.blocked_until IS NOT NULL
                                  OR (bucket.window_started_at <= {backoffDecayCutoff} AND (bucket.blocked_until IS NULL OR bucket.blocked_until <= {backoffDecayCutoff}))
                                    THEN 1
                                ELSE bucket.attempts + 1
                              END) >= {maxAttempts}
                            THEN {now} + (
                                LEAST(
                                    {maxBackoffSeconds}::bigint,
                                    {baseBlockSeconds}::bigint * (POWER(2, LEAST(
                                        CASE WHEN bucket.window_started_at <= {backoffDecayCutoff} AND (bucket.blocked_until IS NULL OR bucket.blocked_until <= {backoffDecayCutoff}) THEN 0 ELSE bucket.consecutive_blocks END,
                                        10
                                    )))::bigint
                                ) * interval '1 second'
                            )
                        ELSE NULL
                    END
                WHERE bucket.blocked_until IS NULL OR bucket.blocked_until <= {now}
                """, ct);
        }

        return _repository.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mfa_rate_limit AS bucket (scope, subject_hash, window_started_at, attempts, blocked_until, consecutive_blocks)
            VALUES (
                {scope},
                {subjectHash},
                {now},
                1,
                CASE WHEN 1 >= {maxAttempts} THEN {initialBlockUntil} ELSE NULL END,
                CASE WHEN 1 >= {maxAttempts} THEN 1 ELSE 0 END
            )
            ON CONFLICT (scope, subject_hash) DO UPDATE SET
                window_started_at = CASE
                    WHEN bucket.window_started_at <= {windowCutoff} OR bucket.blocked_until IS NOT NULL THEN {now}
                    ELSE bucket.window_started_at
                END,
                attempts = CASE
                    WHEN bucket.window_started_at <= {windowCutoff} OR bucket.blocked_until IS NOT NULL THEN 1
                    ELSE bucket.attempts + 1
                END,
                consecutive_blocks = CASE
                    WHEN (CASE WHEN bucket.window_started_at <= {windowCutoff} OR bucket.blocked_until IS NOT NULL THEN 1 ELSE bucket.attempts + 1 END) >= {maxAttempts}
                        THEN 1
                    ELSE 0
                END,
                blocked_until = CASE
                    WHEN (CASE WHEN bucket.window_started_at <= {windowCutoff} OR bucket.blocked_until IS NOT NULL THEN 1 ELSE bucket.attempts + 1 END) >= {maxAttempts}
                        THEN {now} + ({baseBlockSeconds}::bigint * interval '1 second')
                    ELSE NULL
                END
            WHERE bucket.blocked_until IS NULL OR bucket.blocked_until <= {now}
            """, ct);
    }

    private void EnsureRelationalDatabase()
    {
        if (_repository.Database == null || !_repository.Database.IsRelational())
            throw new InvalidOperationException("MfaRateLimiter requires a relational PostgreSQL database for atomic rate-limit updates.");
    }
}
