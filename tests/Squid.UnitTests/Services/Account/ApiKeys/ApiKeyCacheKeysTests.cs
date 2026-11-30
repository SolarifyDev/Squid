using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Message.Enums.Account;

namespace Squid.UnitTests.Services.Account.ApiKeys;

public class ApiKeyCacheKeysTests
{
    public static IEnumerable<object[]> RawKeys() => [[SampleApiKeys.Current], ["q1Z9+/abcdEFGHijklMNOPqrstUVWXyz0123456789A="]];

    [Theory]
    [MemberData(nameof(RawKeys))]
    public void ForRawKey_NeverContainsTheRawKey(string rawKey)
    {
        var cacheKey = ApiKeyCacheKeys.ForRawKey(rawKey);

        cacheKey.ShouldNotContain(rawKey);
        cacheKey.ShouldBe(ApiKeyCacheKeys.For(ApiKeyMaterial.Hash(rawKey)));
    }

    [Fact]
    public void EvictionKeys_RowStillHoldingItsRawKey_AlsoEvictsThePreviousReleasesEntry()
    {
        const string raw = "q1Z9+/abcdEFGHijklMNOPqrstUVWXyz0123456789A=";
        var row = new UserAccountApiKey { ApiKey = raw, KeyHash = ApiKeyMaterial.Hash(raw) };

        ApiKeyCacheKeys.EvictionKeysFor(row).ShouldBe(new[] { ApiKeyCacheKeys.For(row.KeyHash), "auth:apikey:user:" + raw }, ignoreOrder: true);
    }

    [Fact]
    public void EvictionKeys_HashedRow_OnlyTheHashKey_NeverTheRawValue()
    {
        var raw = ApiKeyMaterial.Generate();
        var hash = ApiKeyMaterial.Hash(raw);
        var row = new UserAccountApiKey { ApiKey = ApiKeyMaterial.StoredValue(raw, hash, ApiKeyKind.User), KeyHash = hash };

        var keys = ApiKeyCacheKeys.EvictionKeysFor(row);

        keys.ShouldBe(new[] { ApiKeyCacheKeys.For(hash) });
        keys.ShouldAllBe(k => !k.Contains(raw));
    }

    [Fact]
    public void PreviousReleaseForRawKey_IsTheKeyOlderReplicasCacheUnder()
    {
        ApiKeyCacheKeys.PreviousReleaseForRawKey("abc").ShouldBe("auth:apikey:user:abc");
    }

    [Fact]
    public void For_UsesAPrefixOlderReplicasNeverRead()
    {
        // Older replicas cache a different shape under "auth:apikey:user:{raw}"; sharing that prefix would let one version read the other's entries.
        ApiKeyCacheKeys.For("abc").ShouldBe("auth:apikey:hash:abc");
    }
}
