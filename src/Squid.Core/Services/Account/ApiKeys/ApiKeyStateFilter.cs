using System.Linq.Expressions;
using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Enums.Account;

namespace Squid.Core.Services.Account.ApiKeys;

/// <summary>The predicate of each <see cref="ApiKeyState"/>, at <c>now</c>. The same boundary as <see cref="ApiKeyExpiry.IsExpired"/>: a key is expired from its expiry instant on.</summary>
public static class ApiKeyStateFilter
{
    public static Expression<Func<UserAccountApiKey, bool>> For(ApiKeyState? state, int expiringWithinDays, DateTimeOffset now)
    {
        var horizon = now.AddDays(expiringWithinDays);

        return state switch
        {
            null => k => true,
            ApiKeyState.Active => k => k.ExpiresAt == null || k.ExpiresAt > now,
            ApiKeyState.Expired => k => k.ExpiresAt != null && k.ExpiresAt <= now,
            ApiKeyState.Expiring => k => k.ExpiresAt != null && k.ExpiresAt > now && k.ExpiresAt <= horizon,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, $"Unknown API key state {state}")
        };
    }
}
