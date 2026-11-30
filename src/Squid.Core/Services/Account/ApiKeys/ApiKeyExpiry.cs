namespace Squid.Core.Services.Account.ApiKeys;

public static class ApiKeyExpiry
{
    /// <summary>Upper bound for <c>ExpiresInDays</c> (100 years); keeps the date arithmetic in range.</summary>
    public const int MaxExpiresInDays = 36500;

    /// <summary>The explicit date when given, otherwise <paramref name="expiresInDays"/> from <paramref name="now"/>; neither means the key never expires.</summary>
    public static DateTimeOffset? Resolve(DateTimeOffset? expiresAt, int? expiresInDays, DateTimeOffset now) => expiresAt ?? (expiresInDays.HasValue ? now.AddDays(expiresInDays.Value) : null);

    public static bool IsExpired(DateTimeOffset? expiresAt, DateTimeOffset now) => expiresAt.HasValue && expiresAt.Value <= now;
}
