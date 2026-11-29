using Squid.Core.Persistence.Entities.Account;

namespace Squid.Core.Services.Account.ApiKeys;

/// <summary>
/// The one place the cache key of an authenticated API key is built. Keyed by the key's hash so the raw key never reaches the cache; the prefix differs
/// from the one older replicas use (they cache a different shape under the raw key), so the two versions never read each other's entries.
/// </summary>
public static class ApiKeyCacheKeys
{
    public const string Prefix = "auth:apikey:hash:";
    public const string PreviousReleasePrefix = "auth:apikey:user:";

    public static string For(string keyHash) => Prefix + keyHash;

    public static string ForRawKey(string rawKey) => For(ApiKeyMaterial.Hash(rawKey));

    /// <summary>The key a replica on the previous release caches the owner of <paramref name="rawKey"/> under. Only ever evicted, never written.</summary>
    public static string PreviousReleaseForRawKey(string rawKey) => PreviousReleasePrefix + rawKey;

    /// <summary>Every cache entry that can authenticate <paramref name="key"/>: its hash entry, plus the previous release's entry while the row still holds a presentable raw value.</summary>
    public static string[] EvictionKeysFor(UserAccountApiKey key) => ApiKeyMaterial.IsHashedPlaceholder(key.ApiKey) ? [For(key.KeyHash)] : [For(key.KeyHash), PreviousReleaseForRawKey(key.ApiKey)];
}
