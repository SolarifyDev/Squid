using Squid.Core.Persistence.Entities.Account;

namespace Squid.Core.Services.Account.ApiKeys;

/// <summary>
/// The one place the cache key of an authenticated API key is built. Keyed by the key's hash so the raw key never reaches the cache. The prefix
/// changes whenever the cached shape does, so replicas on different releases never read each other's entries: an entry cached without the key's
/// kind would otherwise be read back as no kind at all, and an AI-agent key would pass as an ordinary one until the entry expired.
/// </summary>
public static class ApiKeyCacheKeys
{
    public const string Prefix = "auth:apikey:v2:hash:";
    public const string PreviousHashPrefix = "auth:apikey:hash:";
    public const string PreviousReleasePrefix = "auth:apikey:user:";

    public static string For(string keyHash) => Prefix + keyHash;

    public static string ForRawKey(string rawKey) => For(ApiKeyMaterial.Hash(rawKey));

    /// <summary>The key a replica on the release before the cached identity carried the key's kind caches it under. Only ever evicted, never written.</summary>
    public static string PreviousHashFor(string keyHash) => PreviousHashPrefix + keyHash;

    /// <summary>The key a replica on the release before keys were hashed caches the owner of <paramref name="rawKey"/> under. Only ever evicted, never written.</summary>
    public static string PreviousReleaseForRawKey(string rawKey) => PreviousReleasePrefix + rawKey;

    /// <summary>Every cache entry that can authenticate <paramref name="key"/>: its hash entries of this and the previous release, plus the raw-key entry while the row still holds a presentable raw value.</summary>
    public static string[] EvictionKeysFor(UserAccountApiKey key) => ApiKeyMaterial.IsHashedPlaceholder(key.ApiKey) ? [For(key.KeyHash), PreviousHashFor(key.KeyHash)] : [For(key.KeyHash), PreviousHashFor(key.KeyHash), PreviousReleaseForRawKey(key.ApiKey)];
}
