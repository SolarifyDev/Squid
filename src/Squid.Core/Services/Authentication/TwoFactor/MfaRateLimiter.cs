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
    private const int PurgeBatchSize = 5000;
    private const int MaxPurgeBatches = 100;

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

    public async Task AcquireAttemptAsync(string accountSubject, string clientIp, CancellationToken ct = default)
    {
        var hasAccount = !string.IsNullOrWhiteSpace(accountSubject);
        var hasIp = !string.IsNullOrWhiteSpace(clientIp);

        if (!hasAccount && !hasIp)
            return;

        var now = _time.GetUtcNow();
        var windowCutoff = now.AddSeconds(-_setting.RateLimitWindowSeconds);
        var blockUntil = now.AddSeconds(_setting.RateLimitBlockSeconds);

        if (hasIp)
        {
            await AcquireBucketAsync(
                MfaRateLimitScopes.Ip,
                clientIp,
                _setting.RateLimitMaxIpAttempts,
                now,
                windowCutoff,
                blockUntil,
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
                    blockUntil,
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
        var blockUntil = now.AddSeconds(_setting.RateLimitBlockSeconds);

        if (!string.IsNullOrWhiteSpace(accountSubject))
        {
            await UpsertFailureAsync(
                MfaRateLimitScopes.Account,
                accountSubject,
                _setting.RateLimitMaxAccountAttempts,
                now,
                windowCutoff,
                blockUntil,
                ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(clientIp))
        {
            await UpsertFailureAsync(
                MfaRateLimitScopes.Ip,
                clientIp,
                _setting.RateLimitMaxIpAttempts,
                now,
                windowCutoff,
                blockUntil,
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

        if (_repository.Database == null || !_repository.Database.IsRelational())
        {
            return await _repository.ExecuteDeleteAsync<MfaRateLimit>(
                r => r.WindowStartedAt <= cutoff && (r.BlockedUntil == null || r.BlockedUntil <= now),
                ct).ConfigureAwait(false);
        }

        var totalDeleted = 0;
        for (var batch = 0; batch < MaxPurgeBatches; batch++)
        {
            var deleted = await _repository.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM mfa_rate_limit
                WHERE ctid IN (
                    SELECT ctid FROM mfa_rate_limit
                    WHERE window_started_at <= {cutoff}
                      AND (blocked_until IS NULL OR blocked_until <= {now})
                    LIMIT {PurgeBatchSize}
                )
                """, ct).ConfigureAwait(false);

            totalDeleted += deleted;

            if (deleted < PurgeBatchSize)
                break;
        }

        return totalDeleted;
    }

    internal string ComputeSubjectHash(string scope, string subject)
    {
        var normalized = string.Equals(scope, MfaRateLimitScopes.Ip, StringComparison.Ordinal)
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
        DateTimeOffset blockUntil,
        CancellationToken ct)
    {
        var subjectHash = ComputeSubjectHash(scope, subject);

        var snapshot = await _repository.Database.SqlQuery<AttemptSnapshot>($"""
            WITH attempt AS (
                INSERT INTO mfa_rate_limit (scope, subject_hash, window_started_at, attempts, blocked_until)
                VALUES ({scope}, {subjectHash}, {now}, 1, CASE WHEN 1 >= {maxAttempts} THEN {blockUntil} ELSE NULL END)
                ON CONFLICT (scope, subject_hash) DO UPDATE SET
                    window_started_at = CASE
                        WHEN mfa_rate_limit.blocked_until IS NOT NULL AND mfa_rate_limit.blocked_until > {now} THEN mfa_rate_limit.window_started_at
                        WHEN mfa_rate_limit.window_started_at <= {windowCutoff}
                          OR (mfa_rate_limit.blocked_until IS NOT NULL AND mfa_rate_limit.blocked_until <= {now})
                        THEN {now}
                        ELSE mfa_rate_limit.window_started_at
                    END,
                    attempts = CASE
                        WHEN mfa_rate_limit.blocked_until IS NOT NULL AND mfa_rate_limit.blocked_until > {now} THEN mfa_rate_limit.attempts + 1
                        WHEN mfa_rate_limit.window_started_at <= {windowCutoff}
                          OR (mfa_rate_limit.blocked_until IS NOT NULL AND mfa_rate_limit.blocked_until <= {now})
                        THEN 1
                        ELSE mfa_rate_limit.attempts + 1
                    END,
                    blocked_until = CASE
                        WHEN mfa_rate_limit.blocked_until IS NOT NULL AND mfa_rate_limit.blocked_until > {now} THEN mfa_rate_limit.blocked_until
                        WHEN (CASE
                                WHEN mfa_rate_limit.window_started_at <= {windowCutoff}
                                  OR (mfa_rate_limit.blocked_until IS NOT NULL AND mfa_rate_limit.blocked_until <= {now})
                                THEN 1
                                ELSE mfa_rate_limit.attempts + 1
                              END) >= {maxAttempts} THEN {blockUntil}
                        ELSE NULL
                    END
                RETURNING attempts, blocked_until
            )
            SELECT attempts AS "Attempts", blocked_until AS "BlockedUntil" FROM attempt
            """).FirstAsync(ct).ConfigureAwait(false);

        if (snapshot.Attempts > maxAttempts)
        {
            var until = snapshot.BlockedUntil ?? blockUntil;
            var retryAfter = Math.Max(1, (int)Math.Ceiling((until - now).TotalSeconds));
            throw new MfaRateLimitedException(retryAfter);
        }
    }

    private async Task RefundBucketAsync(
        string scope,
        string subject,
        int maxAttempts,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var subjectHash = ComputeSubjectHash(scope, subject);

        await _repository.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE mfa_rate_limit
            SET attempts = GREATEST(0, attempts - 1),
                blocked_until = CASE
                    WHEN GREATEST(0, attempts - 1) < {maxAttempts} THEN NULL
                    ELSE blocked_until
                END
            WHERE scope = {scope}
              AND subject_hash = {subjectHash}
              AND (blocked_until IS NULL OR blocked_until > {now})
            """, ct).ConfigureAwait(false);
    }

    private async Task UpsertFailureAsync(
        string scope,
        string subject,
        int maxAttempts,
        DateTimeOffset now,
        DateTimeOffset windowCutoff,
        DateTimeOffset blockUntil,
        CancellationToken ct)
    {
        var subjectHash = ComputeSubjectHash(scope, subject);

        await _repository.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mfa_rate_limit (scope, subject_hash, window_started_at, attempts, blocked_until)
            VALUES ({scope}, {subjectHash}, {now}, 1, CASE WHEN 1 >= {maxAttempts} THEN {blockUntil} ELSE NULL END)
            ON CONFLICT (scope, subject_hash) DO UPDATE SET
                window_started_at = CASE
                    WHEN mfa_rate_limit.window_started_at <= {windowCutoff}
                      OR (mfa_rate_limit.blocked_until IS NOT NULL AND mfa_rate_limit.blocked_until <= {now})
                    THEN {now}
                    ELSE mfa_rate_limit.window_started_at
                END,
                attempts = CASE
                    WHEN mfa_rate_limit.window_started_at <= {windowCutoff}
                      OR (mfa_rate_limit.blocked_until IS NOT NULL AND mfa_rate_limit.blocked_until <= {now})
                    THEN 1
                    ELSE mfa_rate_limit.attempts + 1
                END,
                blocked_until = CASE
                    WHEN mfa_rate_limit.blocked_until IS NOT NULL AND mfa_rate_limit.blocked_until > {now} THEN mfa_rate_limit.blocked_until
                    WHEN (CASE
                            WHEN mfa_rate_limit.window_started_at <= {windowCutoff}
                              OR (mfa_rate_limit.blocked_until IS NOT NULL AND mfa_rate_limit.blocked_until <= {now})
                            THEN 1
                            ELSE mfa_rate_limit.attempts + 1
                          END) >= {maxAttempts} THEN {blockUntil}
                    ELSE NULL
                END
            """, ct).ConfigureAwait(false);
    }

    private sealed class AttemptSnapshot
    {
        public int Attempts { get; set; }

        public DateTimeOffset? BlockedUntil { get; set; }
    }
}
