using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Requests.Account;

namespace Squid.Core.Services.Account.ApiKeys;

/// <summary>What the legacy key list shows of a stored key: never the key or its hash, only a masked form, the hint and the dates.</summary>
public static class ApiKeyProjection
{
    public static ApiKeyDto ToDto(UserAccountApiKey key, DateTimeOffset now) => new()
    {
        Id = key.Id,
        MaskedKey = Mask(key),
        Description = key.Description,
        CreatedDate = key.CreatedDate,
        Hint = key.KeyHint,
        ExpiresAt = key.ExpiresAt,
        LastUsedAt = key.LastUsedAt,
        IsExpired = ApiKeyExpiry.IsExpired(key.ExpiresAt, now)
    };

    public static string Mask(UserAccountApiKey key) => ApiKeyMaterial.IsHashedPlaceholder(key.ApiKey) ? $"{key.KeyHint}****" : MaskPlaintext(key.ApiKey);

    private static string MaskPlaintext(string apiKey)
    {
        if (string.IsNullOrEmpty(apiKey) || apiKey.Length <= 8) return "****";

        return string.Concat(apiKey.AsSpan(0, 4), "****", apiKey.AsSpan(apiKey.Length - 4));
    }
}
