using System.Security.Cryptography;
using System.Text;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Settings.Authentication;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class MfaRecoveryCodeStore(
    IRepository repository,
    IUnitOfWork unitOfWork,
    TwoFactorAuthenticationSetting setting,
    TimeProvider time = null) : IMfaRecoveryCodeStore
{
    private const int CodeEntropyBytes = 10;

    private readonly IRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly IUnitOfWork _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
    private readonly TwoFactorAuthenticationSetting _setting = setting ?? throw new ArgumentNullException(nameof(setting));
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<List<string>> GenerateAndReplaceAsync(int userId, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var count = _setting.RecoveryCodeCount;
        var plaintextCodes = new List<string>(count);
        var entities = new List<MfaRecoveryCode>(count);
        var seenHashes = new HashSet<string>(StringComparer.Ordinal);

        while (plaintextCodes.Count < count)
        {
            var formatted = GenerateFormattedCode();
            var hash = HashNormalizedCode(NormalizeCode(formatted));

            if (!seenHashes.Add(hash))
                continue;

            plaintextCodes.Add(formatted);
            entities.Add(new MfaRecoveryCode
            {
                UserAccountId = userId,
                CodeHash = hash,
                CreatedAt = now,
                UsedAt = null
            });
        }

        await _repository.ExecuteDeleteAsync<MfaRecoveryCode>(c => c.UserAccountId == userId, ct).ConfigureAwait(false);
        await _repository.InsertAllAsync(entities, ct).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        return plaintextCodes;
    }

    public async Task<bool> TryConsumeAsync(int userId, string rawCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawCode))
            return false;

        var normalized = NormalizeCode(rawCode);
        if (normalized.Length == 0)
            return false;

        var hash = HashNormalizedCode(normalized);
        var now = _time.GetUtcNow();

        var rows = await _repository.ExecuteUpdateAsync<MfaRecoveryCode>(
            c => c.UserAccountId == userId && c.CodeHash == hash && c.UsedAt == null,
            s => s.SetProperty(c => c.UsedAt, now),
            ct).ConfigureAwait(false);

        return rows == 1;
    }

    public Task<int> CountUnusedAsync(int userId, CancellationToken ct = default)
    {
        return _repository.CountAsync<MfaRecoveryCode>(
            c => c.UserAccountId == userId && c.UsedAt == null,
            ct);
    }

    public async Task RevokeAllAsync(int userId, CancellationToken ct = default)
    {
        await _repository.ExecuteDeleteAsync<MfaRecoveryCode>(c => c.UserAccountId == userId, ct).ConfigureAwait(false);
    }

    private static string GenerateFormattedCode()
    {
        var bytes = RandomNumberGenerator.GetBytes(CodeEntropyBytes);
        try
        {
            var encoded = TotpFactorProvider.Base32Encode(bytes);
            return $"{encoded[..4]}-{encoded[4..8]}-{encoded[8..12]}-{encoded[12..16]}";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static string NormalizeCode(string rawCode)
    {
        if (string.IsNullOrWhiteSpace(rawCode))
            return string.Empty;

        var builder = new StringBuilder(rawCode.Length);
        foreach (var ch in rawCode)
        {
            if (char.IsWhiteSpace(ch) || ch == '-')
                continue;

            builder.Append(char.ToUpperInvariant(ch));
        }

        return builder.ToString();
    }

    internal static string HashNormalizedCode(string normalizedCode)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedCode));
        return Convert.ToHexStringLower(hash);
    }
}
