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

        ApiKeyCacheKeys.EvictionKeysFor(row).ShouldBe(new[] { ApiKeyCacheKeys.For(row.KeyHash), "auth:apikey:hash:" + row.KeyHash, "auth:apikey:user:" + raw }, ignoreOrder: true);
    }

    [Fact]
    public void EvictionKeys_HashedRow_OnlyTheHashKeys_NeverTheRawValue()
    {
        var raw = ApiKeyMaterial.Generate();
        var hash = ApiKeyMaterial.Hash(raw);
        var row = new UserAccountApiKey { ApiKey = ApiKeyMaterial.StoredValue(raw, hash, ApiKeyKind.User), KeyHash = hash };

        var keys = ApiKeyCacheKeys.EvictionKeysFor(row);

        keys.ShouldBe(new[] { ApiKeyCacheKeys.For(hash), "auth:apikey:hash:" + hash }, ignoreOrder: true, customMessage: "a replica on the previous release caches the same key under the hash prefix without the kind; revoking must evict that entry too");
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
        // The previous release caches identities without the key's kind under "auth:apikey:hash:{hash}" (the one before, under "auth:apikey:user:{raw}").
        // Reading such an entry would yield kind 0, so an AI-agent key would pass as an ordinary one until the entry expired.
        ApiKeyCacheKeys.For("abc").ShouldBe("auth:apikey:v2:hash:abc");
    }

    [Fact]
    public void PreviousHashFor_IsTheKeyThePreviousReleaseCachesUnder()
    {
        ApiKeyCacheKeys.PreviousHashFor("abc").ShouldBe("auth:apikey:hash:abc");
    }
}
