using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Caching;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;

namespace Squid.Core.Services.Account.ApiKeys;

public interface IApiKeyAuthenticationService : IScopedDependency
{
    /// <summary>The owner of the presented key, or null when the key is unknown, disabled, expired, or its owner is disabled.</summary>
    Task<UserAccountDto?> AuthenticateAsync(string rawKey, CancellationToken ct = default);

    /// <summary>The outcome for the presented key and, when it authenticated, the key's identity. Same rules and side effects as <see cref="AuthenticateAsync"/>.</summary>
    Task<ApiKeyAuthenticationResultDto> AuthenticateKeyAsync(string rawKey, CancellationToken ct = default);

    /// <summary>Writes <c>last_used_at</c> at most once per key per <see cref="ApiKeyUsageGate.Interval"/>. Never throws: a failed write only gets logged.</summary>
    Task RecordUseAsync(int keyId, DateTimeOffset now, CancellationToken ct = default);
}

public class ApiKeyAuthenticationService : IApiKeyAuthenticationService
{
    private static readonly TimeSpan CacheExpiry = TimeSpan.FromHours(1);

    private readonly IRepository _repository;
    private readonly IAccountService _accountService;
    private readonly ICacheManager _cacheManager;
    private readonly ApiKeyUsageGate _usageGate;

    public ApiKeyAuthenticationService(IRepository repository, IAccountService accountService, ICacheManager cacheManager, ApiKeyUsageGate usageGate)
    {
        _repository = repository;
        _accountService = accountService;
        _cacheManager = cacheManager;
        _usageGate = usageGate;
    }

    public async Task<UserAccountDto?> AuthenticateAsync(string rawKey, CancellationToken ct = default)
    {
        var result = await AuthenticateKeyAsync(rawKey, ct).ConfigureAwait(false);

        return result.Identity?.User;
    }

    public async Task<ApiKeyAuthenticationResultDto> AuthenticateKeyAsync(string rawKey, CancellationToken ct = default)
    {
        var keyHash = ApiKeyMaterial.Hash(rawKey);
        var identity = await LoadIdentityAsync(keyHash, ct).ConfigureAwait(false);

        if (identity == null) return Outcome(ApiKeyAuthenticationOutcome.Rejected);

        if (identity.User.IsDisabled) return await RejectDisabledOwnerAsync(identity, keyHash, ct).ConfigureAwait(false);

        if (ApiKeyExpiry.IsExpired(identity.ExpiresAt, DateTimeOffset.UtcNow)) return RejectExpired(identity);

        await RecordUseAsync(identity.KeyId, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);

        return Outcome(ApiKeyAuthenticationOutcome.Authenticated, identity);
    }

    public async Task RecordUseAsync(int keyId, DateTimeOffset now, CancellationToken ct = default)
    {
        if (!_usageGate.TryOpen(keyId, now)) return;

        try
        {
            await WriteLastUsedAsync(keyId, now, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not record the last use of API key {ApiKeyId}; authentication is unaffected", keyId);
        }
    }

    private async Task<ApiKeyIdentityDto?> LoadIdentityAsync(string keyHash, CancellationToken ct)
    {
        var cacheSetting = new RedisCachingSetting(expiry: CacheExpiry);

        return await _cacheManager.GetOrAddAsync(ApiKeyCacheKeys.For(keyHash), async _ => await FindIdentityAsync(keyHash, ct).ConfigureAwait(false), cacheSetting, ct).ConfigureAwait(false);
    }

    private async Task<ApiKeyIdentityDto?> FindIdentityAsync(string keyHash, CancellationToken ct)
    {
        var key = await _repository.QueryNoTracking(ApiKeyLookup.ActiveByHash(keyHash)).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (key == null) return null;

        var user = await _accountService.GetByIdAsync(key.UserAccountId, ct).ConfigureAwait(false);

        if (user == null) return null;

        return new ApiKeyIdentityDto { KeyId = key.Id, KeyHint = key.KeyHint, ExpiresAt = key.ExpiresAt, Kind = key.Kind, User = user };
    }

    private async Task<ApiKeyAuthenticationResultDto> RejectDisabledOwnerAsync(ApiKeyIdentityDto identity, string keyHash, CancellationToken ct)
    {
        Log.Information("API key {ApiKeyId} ({ApiKeyHint}) rejected: its owner {UserId} is disabled", identity.KeyId, identity.KeyHint, identity.User.Id);

        await _cacheManager.RemoveAsync(ApiKeyCacheKeys.For(keyHash), new RedisCachingSetting(), ct).ConfigureAwait(false);

        return Outcome(ApiKeyAuthenticationOutcome.Rejected);
    }

    private static ApiKeyAuthenticationResultDto RejectExpired(ApiKeyIdentityDto identity)
    {
        Log.Warning("API key {ApiKeyId} ({ApiKeyHint}) of user {UserId} rejected: expired at {ExpiresAt}", identity.KeyId, identity.KeyHint, identity.User.Id, identity.ExpiresAt);

        return Outcome(ApiKeyAuthenticationOutcome.Expired);
    }

    private static ApiKeyAuthenticationResultDto Outcome(ApiKeyAuthenticationOutcome outcome, ApiKeyIdentityDto identity = null) => new() { Outcome = outcome, Identity = identity };

    private Task<int> WriteLastUsedAsync(int keyId, DateTimeOffset now, CancellationToken ct)
    {
        var writtenBefore = now - _usageGate.Interval;

        return _repository.ExecuteUpdateAsync<UserAccountApiKey>(k => k.Id == keyId && (k.LastUsedAt == null || k.LastUsedAt <= writtenBefore), s => s.SetProperty(k => k.LastUsedAt, now), ct);
    }
}
