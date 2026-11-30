using System.Linq.Expressions;
using Squid.Core.Persistence.Entities.Account;

namespace Squid.Core.Services.Account.ApiKeys;

/// <summary>The one predicate that finds an enabled key from what a caller presented: by the hash of the presented value, never by the plaintext column.</summary>
public static class ApiKeyLookup
{
    public static Expression<Func<UserAccountApiKey, bool>> ActiveByRawKey(string rawKey) => ActiveByHash(ApiKeyMaterial.Hash(rawKey));

    public static Expression<Func<UserAccountApiKey, bool>> ActiveByHash(string keyHash) => x => x.KeyHash == keyHash && !x.IsDisabled;
}
