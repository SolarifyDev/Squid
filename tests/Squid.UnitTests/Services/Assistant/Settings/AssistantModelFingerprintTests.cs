using System.Linq;
using System.Text.Json.Nodes;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Settings;

public class AssistantModelFingerprintTests
{
    private static ModelConnection Connection(string endpoint = "https://a.example", string key = "k", string model = "m") => new(endpoint, key, model, TimeSpan.FromSeconds(1));

    [Fact]
    public void SameConfig_SameFingerprint_AndTheTimeoutDoesNotMatter()
    {
        AssistantModelFingerprint.Compute("f", Connection()).ShouldBe(AssistantModelFingerprint.Compute("f", Connection() with { RequestTimeout = TimeSpan.FromMinutes(9) }));
    }

    [Theory]
    [InlineData("other", "https://a.example", "k", "m")]
    [InlineData("f", "https://b.example", "k", "m")]
    [InlineData("f", "https://a.example", "k2", "m")]
    [InlineData("f", "https://a.example", "k", "m2")]
    [InlineData("f", "https://a.example", null, "m")]
    public void AnyChange_InvalidatesTheFingerprint(string format, string endpoint, string key, string model)
    {
        AssistantModelFingerprint.Compute(format, Connection(endpoint, key, model)).ShouldNotBe(AssistantModelFingerprint.Compute("f", Connection()));
    }

    [Fact]
    public void TheFingerprint_DoesNotContainTheKey()
    {
        AssistantModelFingerprint.Compute("f", Connection(key: "test-key-not-real")).ShouldNotContain("test-key-not-real");
    }

    [Fact]
    public void AConnectionWithoutExtraFields_KeepsTheFingerprintItAlwaysHad()
    {
        AssistantModelFingerprint.Compute("f", Connection()).ShouldBe("867B2761F84BA7551B070A0DCE7C480626CF6B72B1AAC8228043203622C6A699");
        AssistantModelFingerprint.Compute("f", Connection() with { ExtraRequestFields = new JsonObject() }).ShouldBe("867B2761F84BA7551B070A0DCE7C480626CF6B72B1AAC8228043203622C6A699", "no extra fields is the same as an empty object");
    }

    [Fact]
    public void TheExtraFieldsSentToTheModel_ArePartOfWhatWasTested()
    {
        var plain = AssistantModelFingerprint.Compute("f", Connection());
        var withExtra = AssistantModelFingerprint.Compute("f", Connection() with { ExtraRequestFields = JsonNode.Parse("{\"reasoning_effort\":\"high\"}").AsObject() });
        var otherExtra = AssistantModelFingerprint.Compute("f", Connection() with { ExtraRequestFields = JsonNode.Parse("{\"reasoning_effort\":\"low\"}").AsObject() });

        new[] { plain, withExtra, otherExtra }.Distinct().Count().ShouldBe(3);
        AssistantModelFingerprint.Compute("f", Connection() with { ExtraRequestFields = JsonNode.Parse("{\"reasoning_effort\":\"high\"}").AsObject() }).ShouldBe(withExtra);
        AssistantModelFingerprint.Compute("f", Connection() with { MaxOutputTokens = 2000 }).ShouldBe(plain, "the output limit is a limit, not something the extra fields could break");
    }

    [Fact]
    public void TheOrderOfTheExtraFields_DoesNotMatter_BecauseTheStoredJsonbReordersThem()
    {
        var written = JsonNode.Parse("{\"reasoning_effort\":\"low\",\"top_p\":null,\"thinking\":{\"type\":\"enabled\",\"budget_tokens\":8000}}").AsObject();
        var readBack = JsonNode.Parse("{\"top_p\":null,\"thinking\":{\"type\":\"enabled\",\"budget_tokens\":8000},\"reasoning_effort\":\"low\"}").AsObject();
        var reorderedInside = JsonNode.Parse("{\"top_p\":null,\"thinking\":{\"budget_tokens\":8000,\"type\":\"enabled\"},\"reasoning_effort\":\"low\"}").AsObject();

        AssistantModelFingerprint.Compute("f", Connection() with { ExtraRequestFields = written }).ShouldBe(AssistantModelFingerprint.Compute("f", Connection() with { ExtraRequestFields = readBack }));
        AssistantModelFingerprint.Compute("f", Connection() with { ExtraRequestFields = written }).ShouldBe(AssistantModelFingerprint.Compute("f", Connection() with { ExtraRequestFields = reorderedInside }));
    }

    [Fact]
    public void TheOrderOfAnArray_IsMeaning_SoItDoesMatter()
    {
        var one = JsonNode.Parse("{\"stop\":[\"a\",\"b\"]}").AsObject();
        var other = JsonNode.Parse("{\"stop\":[\"b\",\"a\"]}").AsObject();

        AssistantModelFingerprint.Compute("f", Connection() with { ExtraRequestFields = one }).ShouldNotBe(AssistantModelFingerprint.Compute("f", Connection() with { ExtraRequestFields = other }));
    }
}
