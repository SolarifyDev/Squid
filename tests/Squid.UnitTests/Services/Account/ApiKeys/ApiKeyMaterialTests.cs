using System.Linq;
using System.Text.RegularExpressions;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Message.Enums.Account;

namespace Squid.UnitTests.Services.Account.ApiKeys;

public class ApiKeyMaterialTests
{
    private static readonly Regex NewFormat = new("^API-[A-Z0-9]{32}$", RegexOptions.Compiled);

    [Fact]
    public void Generate_ProducesPrefixAnd32UppercaseAlphanumerics()
    {
        var key = ApiKeyMaterial.Generate();

        key.Length.ShouldBe(36);
        NewFormat.IsMatch(key).ShouldBeTrue(customMessage: $"'{key}' does not match API- + 32 chars of [A-Z0-9]");
    }

    [Fact]
    public void Generate_ManySamples_AreAllWellFormedAndUnique()
    {
        var keys = Enumerable.Range(0, 20_000).Select(_ => ApiKeyMaterial.Generate()).ToList();

        keys.ShouldAllBe(k => NewFormat.IsMatch(k));
        keys.Distinct().Count().ShouldBe(keys.Count);
    }

    [Fact]
    public void Generate_UsesEveryAlphabetCharacter_WithoutVisibleBias()
    {
        var counts = Enumerable.Range(0, 20_000).SelectMany(_ => ApiKeyMaterial.Generate().Substring(4)).GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());

        var expected = 20_000 * 32 / 36.0;

        counts.Keys.OrderBy(c => c).ShouldBe("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ".ToCharArray());
        counts.Values.ShouldAllBe(n => Math.Abs(n - expected) < expected * 0.05, "every character should appear within 5% of a uniform share; a modulo-biased generator skews the low characters");
    }

    [Fact]
    public void Hash_IsLowercaseHexSha256_AndDeterministic()
    {
        ApiKeyMaterial.Hash("abc").ShouldBe("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        ApiKeyMaterial.Hash("API-ABC").ShouldBe(ApiKeyMaterial.Hash("API-ABC"));
        ApiKeyMaterial.Hash("API-ABC").ShouldNotBe(ApiKeyMaterial.Hash("API-ABD"));
    }

    public static IEnumerable<object[]> HintCases() => [[SampleApiKeys.Current, SampleApiKeys.CurrentHint], ["q1Z9+/abcdEFGHijklMNOPqrstUVWXyz0123456789A=", "q1Z9"], ["SHARED-KEY-BEFORE-ROTATION", "SHAR"], ["abc", "abc"]];

    [Theory]
    [MemberData(nameof(HintCases))]
    public void Hint_NewFormatShowsEightCharacters_LegacyShowsFour(string rawKey, string expectedHint)
    {
        ApiKeyMaterial.Hint(rawKey).ShouldBe(expectedHint);
    }

    public static IEnumerable<object[]> FormatCases() =>
    [
        [ApiKeyMaterial.Generate(), true],
        [SampleApiKeys.Current, true],
        [SampleApiKeys.Current[..^1], false],
        [SampleApiKeys.Current + "A", false],
        ["api-" + SampleApiKeys.Current[4..], false],
        ["SHARED-KEY-BEFORE-ROTATION", false],
        ["", false],
        [null, false]
    ];

    [Theory]
    [MemberData(nameof(FormatCases))]
    public void IsCurrentFormat_IsThePrefixPlus32Characters(string rawKey, bool expected)
    {
        ApiKeyMaterial.IsCurrentFormat(rawKey).ShouldBe(expected);
    }

    [Fact]
    public void StoredValue_UserKey_IsAPlaceholderThatCannotBePresented()
    {
        var raw = ApiKeyMaterial.Generate();
        var hash = ApiKeyMaterial.Hash(raw);

        var stored = ApiKeyMaterial.StoredValue(raw, hash, ApiKeyKind.User);

        stored.ShouldNotContain(raw);
        stored.ShouldContain('\n', customMessage: "a line break can never arrive in an HTTP header value, so an old replica's plaintext lookup can never match it");
        stored.Length.ShouldBeLessThanOrEqualTo(128);
        ApiKeyMaterial.IsHashedPlaceholder(stored).ShouldBeTrue();
    }

    [Fact]
    public void StoredValue_BootstrapKey_KeepsTheRawValue()
    {
        var raw = ApiKeyMaterial.Generate();

        var stored = ApiKeyMaterial.StoredValue(raw, ApiKeyMaterial.Hash(raw), ApiKeyKind.Bootstrap);

        stored.ShouldBe(raw);
        ApiKeyMaterial.IsHashedPlaceholder(stored).ShouldBeFalse();
    }
}
