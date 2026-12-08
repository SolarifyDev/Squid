using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;

namespace Squid.Core.Services.Account.ApiKeys;

/// <summary>
/// Whether the API key a one-time ticket (package upload, target enrollment) was issued through could still call: enabled, unexpired and still its
/// user's. A ticket issued in a signed-in session (no key) passes. The one rule both tickets follow, so a revoked key ends its tickets alike.
/// </summary>
public interface IIssuingApiKeyCheck : IScopedDependency
{
    Task<bool> IsStillValidAsync(int userId, int? apiKeyId, CancellationToken ct);
}

public sealed class IssuingApiKeyCheck(IRepository repository, TimeProvider time = null) : IIssuingApiKeyCheck
{
    public async Task<bool> IsStillValidAsync(int userId, int? apiKeyId, CancellationToken ct)
    {
        if (apiKeyId is not { } keyId) return true;

        var key = await repository.QueryNoTracking<UserAccountApiKey>(k => k.Id == keyId && k.UserAccountId == userId && !k.IsDisabled).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return key != null && !ApiKeyExpiry.IsExpired(key.ExpiresAt, (time ?? TimeProvider.System).GetUtcNow());
    }
}
