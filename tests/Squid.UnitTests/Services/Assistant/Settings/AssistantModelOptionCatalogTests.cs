using System.Linq;
using System.Reflection;
using System.Text.Json;
using Squid.Core.Services.Assistant.Models.Formats.Anthropic;
using Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Settings;

/// <summary>The optional settings are defined once, in the catalog: their keys, labels, defaults and ranges, validation, the descriptors a screen renders, and the one JSON document they are stored as.</summary>
public class AssistantModelOptionCatalogTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static List<string> Problems(AssistantModelOptions options) => AssistantModelOptionCatalog.Validate(options);

    [Fact]
    public void EveryPropertyOfTheOptions_HasExactlyOneDefinition_UnderItsJsonName()
    {
        var properties = typeof(AssistantModelOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).OrderBy(n => n).ToList();

        AssistantModelOptionCatalog.All.Select(d => d.Key).OrderBy(n => n).ToList().ShouldBe(properties, customMessage: "a setting without a definition would never be validated or described, and a definition without a property could not be stored");
    }

    [Fact]
    public void TheKeys_AreTheOnesTheWebFormAndTheStoredDocumentUse()
    {
        AssistantModelOptionCatalog.All.Select(d => d.Key).ShouldBe(["maxRunMinutes", "maxSteps", "maxOutputTokens", "contextWindowTokens", "maxConcurrentRuns", "extraRequestFields", "allowLocalEngines"]);
    }

    [Fact]
    public void TheDefinitions_SayWhatEachSettingMeans_Defaults_AndRanges()
    {
        var byKey = AssistantModelOptionCatalog.All.ToDictionary(d => d.Key);

        (byKey["maxRunMinutes"].Default, byKey["maxRunMinutes"].Min, byKey["maxRunMinutes"].Max).ShouldBe((null, 1, 1440));
        (byKey["maxSteps"].Default, byKey["maxSteps"].Min, byKey["maxSteps"].Max).ShouldBe((200, 1, 1000));
        (byKey["maxOutputTokens"].Default, byKey["maxOutputTokens"].Min, byKey["maxOutputTokens"].Max).ShouldBe((null, 256, 200_000));
        (byKey["contextWindowTokens"].Default, byKey["contextWindowTokens"].Min, byKey["contextWindowTokens"].Max).ShouldBe((128_000, 8_000, 2_000_000));
        (byKey["maxConcurrentRuns"].Default, byKey["maxConcurrentRuns"].Min, byKey["maxConcurrentRuns"].Max).ShouldBe((10, 1, 100));
        byKey["extraRequestFields"].MaxLength.ShouldBe(8192);
        byKey["extraRequestFields"].Kind.ShouldBe(AssistantModelOptionKind.JsonObject);
        AssistantModelOptionCatalog.All.ShouldAllBe(d => !string.IsNullOrWhiteSpace(d.Label) && !string.IsNullOrWhiteSpace(d.HelpText) && !string.IsNullOrWhiteSpace(d.DefaultText));
    }

    [Fact]
    public void TheDescriptors_AreTheDefinitions_AndEveryFormatCarriesThem()
    {
        var descriptors = AssistantModelOptionCatalog.Describe();

        descriptors.Select(d => d.Key).ShouldBe(AssistantModelOptionCatalog.All.Select(d => d.Key));
        descriptors.Single(d => d.Key == "maxSteps").ShouldBeEquivalentTo(new AssistantModelOptionDescriptor { Key = "maxSteps", Label = "Max model calls per run", Kind = AssistantModelOptionKind.Integer, HelpText = descriptors.Single(d => d.Key == "maxSteps").HelpText, DefaultText = "200", DefaultValue = 200, Min = 1, Max = 1000 });
        new OpenAiChatModelClient(null).Describe().Options.Select(o => o.Key).ShouldBe(descriptors.Select(d => d.Key));
        new AnthropicModelClient(null).Describe().Options.Select(o => o.Key).ShouldBe(descriptors.Select(d => d.Key));
    }

    [Theory]
    [InlineData("maxRunMinutes", 1, 1440)]
    [InlineData("maxSteps", 1, 1000)]
    [InlineData("maxOutputTokens", 256, 200_000)]
    [InlineData("contextWindowTokens", 8_000, 2_000_000)]
    [InlineData("maxConcurrentRuns", 1, 100)]
    public void AnIntegerOption_MustBeInItsRange_BothEndsAllowed(string key, int min, int max)
    {
        Problems(With(key, min)).ShouldBeEmpty();
        Problems(With(key, max)).ShouldBeEmpty();
        Problems(With(key, min - 1)).ShouldHaveSingleItem().ShouldContain($"between {min} and {max}");
        Problems(With(key, max + 1)).ShouldHaveSingleItem().ShouldContain($"between {min} and {max}");
    }

    private static AssistantModelOptions With(string key, int value) => key switch
    {
        "maxRunMinutes" => new AssistantModelOptions { MaxRunMinutes = value },
        "maxSteps" => new AssistantModelOptions { MaxSteps = value },
        "maxOutputTokens" => new AssistantModelOptions { MaxOutputTokens = value },
        "contextWindowTokens" => new AssistantModelOptions { ContextWindowTokens = value },
        _ => new AssistantModelOptions { MaxConcurrentRuns = value }
    };

    [Fact]
    public void NothingSet_IsValid_AndNullOptionsAreNothingSet()
    {
        Problems(new AssistantModelOptions()).ShouldBeEmpty();
        Problems(null).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("model")]
    [InlineData("messages")]
    [InlineData("system")]
    [InlineData("tools")]
    [InlineData("stream")]
    [InlineData("Stream")]
    [InlineData("MODEL")]
    public void ExtraFields_MayNotTouchWhatTheAssistantOwns(string field)
    {
        Problems(new AssistantModelOptions { ExtraRequestFields = Json($"{{\"{field}\":null,\"temperature\":0.2}}") }).ShouldHaveSingleItem().ShouldContain($"\"{field}\"");
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("\"text\"")]
    [InlineData("5")]
    [InlineData("true")]
    public void ExtraFields_MustBeAJsonObject(string json)
    {
        Problems(new AssistantModelOptions { ExtraRequestFields = Json(json) }).ShouldHaveSingleItem().ShouldContain("JSON object");
    }

    [Fact]
    public void ExtraFields_AreAtMostEightKilobytes_OfJsonText()
    {
        var fits = Json($"{{\"note\":\"{new string('a', 8192 - 11)}\"}}");
        var tooBig = Json($"{{\"note\":\"{new string('a', 8192 - 10)}\"}}");

        System.Text.Encoding.UTF8.GetByteCount(fits.GetRawText()).ShouldBe(8192);
        Problems(new AssistantModelOptions { ExtraRequestFields = fits }).ShouldBeEmpty();
        Problems(new AssistantModelOptions { ExtraRequestFields = tooBig }).ShouldHaveSingleItem().ShouldContain("8 KB");
    }

    [Fact]
    public void ExtraFields_AreCountedInBytes_NotCharacters()
    {
        var multibyte = Json($"{{\"note\":\"{new string('你', 3000)}\"}}");

        Problems(new AssistantModelOptions { ExtraRequestFields = multibyte }).ShouldHaveSingleItem().ShouldContain("8 KB");
    }

    [Fact]
    public void ExtraFields_CanSetAndRemoveOrdinaryFields()
    {
        Problems(new AssistantModelOptions { ExtraRequestFields = Json("{\"reasoning_effort\":\"high\",\"top_p\":null,\"thinking\":{\"type\":\"enabled\",\"budget_tokens\":8000}}") }).ShouldBeEmpty();
    }

    [Fact]
    public void Resolve_AppliesEveryDefault_WhenNothingIsSet()
    {
        var limits = AssistantModelOptionCatalog.Resolve(new AssistantModelOptions());

        limits.MaxRunDuration.ShouldBeNull("no time limit unless one is set");
        limits.MaxSteps.ShouldBe(200);
        limits.MaxOutputTokens.ShouldBeNull();
        limits.ContextWindowTokens.ShouldBe(128_000);
        limits.MaxConcurrentRuns.ShouldBe(10);
        limits.ExtraRequestFields.ShouldBeNull();
        AssistantModelOptionCatalog.Resolve(null).ShouldBeEquivalentTo(limits);
    }

    [Fact]
    public void Resolve_KeepsWhatIsSet()
    {
        var limits = AssistantModelOptionCatalog.Resolve(new AssistantModelOptions { MaxRunMinutes = 90, MaxSteps = 7, MaxOutputTokens = 2048, ContextWindowTokens = 32_000, MaxConcurrentRuns = 4, ExtraRequestFields = Json("{\"a\":1}") });

        limits.MaxRunDuration.ShouldBe(TimeSpan.FromMinutes(90));
        (limits.MaxSteps, limits.MaxOutputTokens, limits.ContextWindowTokens, limits.MaxConcurrentRuns).ShouldBe((7, 2048, 32_000, 4));
        limits.ExtraRequestFields["a"].GetValue<int>().ShouldBe(1);
    }

    [Fact]
    public void Normalize_TurnsAnEmptyObjectIntoNone_AndWritesCompactJson()
    {
        AssistantModelOptionCatalog.Normalize(new AssistantModelOptions { ExtraRequestFields = Json("{ }") }).ExtraRequestFields.ShouldBeNull();
        AssistantModelOptionCatalog.Normalize(new AssistantModelOptions { ExtraRequestFields = Json("{ \"a\" : 1,\n \"b\" : null }") }).ExtraRequestFields.Value.GetRawText().ShouldBe("{\"a\":1,\"b\":null}");
    }

    [Fact]
    public void TheStoredDocument_HoldsOnlyWhatIsSet_AndKeepsANullThatRemovesAField()
    {
        var json = AssistantModelOptionsJson.Serialize(new AssistantModelOptions { MaxSteps = 7, ExtraRequestFields = Json("{\"top_p\":null,\"thinking\":{\"type\":\"enabled\"}}") });

        json.ShouldBe("{\"maxSteps\":7,\"extraRequestFields\":{\"top_p\":null,\"thinking\":{\"type\":\"enabled\"}}}");
        AssistantModelOptionsJson.Serialize(new AssistantModelOptions()).ShouldBe("{}");
        AssistantModelOptionsJson.Parse(json).ExtraRequestFields.Value.GetRawText().ShouldBe("{\"top_p\":null,\"thinking\":{\"type\":\"enabled\"}}");
        AssistantModelOptionsJson.Parse(json).MaxSteps.ShouldBe(7);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void ADocumentThatIsEmptyOrBroken_IsAllUnset(string json)
    {
        AssistantModelOptionsJson.Parse(json).ShouldBeEquivalentTo(new AssistantModelOptions());
    }

    [Fact]
    public void ASettingThisVersionDoesNotKnow_IsIgnored_SoANewerReplicaCannotBreakAnOlderOne()
    {
        var options = AssistantModelOptionsJson.Parse("{\"maxSteps\":9,\"aSettingFromTheFuture\":{\"x\":1}}");

        options.MaxSteps.ShouldBe(9);
    }

    [Fact]
    public void AllowLocalEngines_IsABoolean_OnWhenUnset_AndOffOnlyWhenSwitchedOff()
    {
        var definition = AssistantModelOptionCatalog.All.Single(d => d.Key == "allowLocalEngines");

        definition.Kind.ShouldBe(AssistantModelOptionKind.Boolean);
        definition.DefaultBoolean.ShouldBe(true);
        AssistantModelOptionCatalog.Describe().Single(d => d.Key == "allowLocalEngines").DefaultBoolean.ShouldBe(true);
        AssistantModelOptionCatalog.Resolve(null).AllowLocalEngines.ShouldBeTrue();
        AssistantModelOptionCatalog.Resolve(new AssistantModelOptions()).AllowLocalEngines.ShouldBeTrue();
        AssistantModelOptionCatalog.Resolve(new AssistantModelOptions { AllowLocalEngines = true }).AllowLocalEngines.ShouldBeTrue();
        AssistantModelOptionCatalog.Resolve(new AssistantModelOptions { AllowLocalEngines = false }).AllowLocalEngines.ShouldBeFalse();
        Problems(new AssistantModelOptions { AllowLocalEngines = false }).ShouldBeEmpty();
    }

    [Fact]
    public void AllowLocalEngines_IsKeptByTheStoredDocument_AndAnUnsetOneIsLeftOut()
    {
        var off = AssistantModelOptionsJson.Parse(AssistantModelOptionsJson.Serialize(new AssistantModelOptions { AllowLocalEngines = false }));

        off.AllowLocalEngines.ShouldBe(false);
        AssistantModelOptionsJson.Serialize(new AssistantModelOptions()).ShouldBe(AssistantModelOptionsJson.Empty);
        AssistantModelOptionsJson.Parse("{\"maxSteps\":5}").AllowLocalEngines.ShouldBeNull();
    }
}
