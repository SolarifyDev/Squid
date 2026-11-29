using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Requests.Account;

namespace Squid.Core.Services.Account.ApiKeys;

/// <summary>What people see of a stored key: never the key or its hash, only a masked form, the hint and the dates.</summary>
public static class ApiKeyProjection
{
    public static ApiKeyDto ToDto(UserAccountApiKey key, DateTimeOffset now) => Fill(new ApiKeyDto(), key, now);

    public static T Fill<T>(T dto, UserAccountApiKey key, DateTimeOffset now) where T : ApiKeyDto
    {
        dto.Id = key.Id;
        dto.MaskedKey = Mask(key);
        dto.Description = key.Description;
        dto.CreatedDate = key.CreatedDate;
        dto.Hint = key.KeyHint;
        dto.ExpiresAt = key.ExpiresAt;
        dto.LastUsedAt = key.LastUsedAt;
        dto.IsExpired = ApiKeyExpiry.IsExpired(key.ExpiresAt, now);

        return dto;
    }

    public static string Mask(UserAccountApiKey key) => ApiKeyMaterial.IsHashedPlaceholder(key.ApiKey) ? $"{key.KeyHint}****" : MaskPlaintext(key.ApiKey);

    private static string MaskPlaintext(string apiKey)
    {
        if (string.IsNullOrEmpty(apiKey) || apiKey.Length <= 8) return "****";

        return string.Concat(apiKey.AsSpan(0, 4), "****", apiKey.AsSpan(apiKey.Length - 4));
    }
}
