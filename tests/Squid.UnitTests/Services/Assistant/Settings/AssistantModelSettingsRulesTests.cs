using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Settings;

public class AssistantModelSettingsRulesTests
{
    private static readonly AssistantModelFormatDescriptor KeyOptional = Format(keyRequired: false);
    private static readonly AssistantModelFormatDescriptor KeyRequired = Format(keyRequired: true);

    [Fact]
    public void ValidSettings_HaveNoProblems()
    {
        AssistantModelSettingsRules.Validate(KeyRequired, "https://api.example.com/v1", "test-key-not-real", "m", new AssistantModelLimits()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("api.example.com")]
    [InlineData("ftp://api.example.com")]
    [InlineData("https://user:pw@api.example.com")]
    [InlineData("https://api.example.com/v1?key=abc")]
    public void BadEndpoints_AreRefused(string endpoint)
    {
        AssistantModelSettingsRules.Validate(KeyOptional, endpoint, null, "m", new AssistantModelLimits()).ShouldHaveSingleItem().ShouldContain("Endpoint");
    }

    [Fact]
    public void LocalHttpEndpoints_AreAllowed_ForOllama()
    {
        AssistantModelSettingsRules.Validate(KeyOptional, "http://localhost:11434/v1", null, "llama", new AssistantModelLimits()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true, null, 1)]
    [InlineData(true, "", 1)]
    [InlineData(true, "k", 0)]
    [InlineData(false, null, 0)]
    public void TheKey_IsRequiredOnlyWhenTheFormatSaysSo(bool required, string key, int problems)
    {
        AssistantModelSettingsRules.Validate(required ? KeyRequired : KeyOptional, "https://a.example", key, "m", new AssistantModelLimits()).Count.ShouldBe(problems);
    }

    [Fact]
    public void ModelIsRequired_AndLimited()
    {
        AssistantModelSettingsRules.Validate(KeyOptional, "https://a.example", null, " ", new AssistantModelLimits()).ShouldHaveSingleItem().ShouldContain("Model");
        AssistantModelSettingsRules.Validate(KeyOptional, "https://a.example", null, new string('m', 256), new AssistantModelLimits()).ShouldHaveSingleItem().ShouldContain("255");
    }

    [Theory]
    [InlineData(0, 25, 4096, 300)]
    [InlineData(51, 25, 4096, 300)]
    [InlineData(3, 0, 4096, 300)]
    [InlineData(3, 101, 4096, 300)]
    [InlineData(3, 25, 63, 300)]
    [InlineData(3, 25, 4096, 9)]
    [InlineData(3, 25, 4096, 3601)]
    public void LimitsOutsideTheirRange_AreRefused(int conversations, int turns, int tokens, int seconds)
    {
        var limits = new AssistantModelLimits { MaxConcurrentConversations = conversations, MaxTurnsPerRun = turns, MaxOutputTokensPerTurn = tokens, MaxRunDurationSeconds = seconds };

        AssistantModelSettingsRules.Validate(KeyOptional, "https://a.example", null, "m", limits).ShouldHaveSingleItem();
    }

    [Fact]
    public void DefaultLimits_AreTheCodeDefaults()
    {
        var limits = new AssistantModelLimits();

        (limits.MaxConcurrentConversations, limits.MaxTurnsPerRun, limits.MaxOutputTokensPerTurn, limits.MaxRunDurationSeconds).ShouldBe((3, 25, 4096, 300));
        new AssistantModelSettings().ToLimits().MaxTurnsPerRun.ShouldBe(25);
    }

    [Fact]
    public void ResolveKey_PrefersTheTypedKey_Trimmed()
    {
        AssistantModelSettingsRules.ResolveKey("  typed  ", "https://other.example", new AssistantModelSettings { Endpoint = "https://a.example", ApiKey = "stored" }).ShouldBe("typed");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveKey_KeepsTheStoredKey_WhileTheOriginIsUnchanged(string typed)
    {
        var stored = new AssistantModelSettings { Endpoint = "https://api.example.com/v1", ApiKey = "stored" };

        AssistantModelSettingsRules.ResolveKey(typed, "https://API.example.com/other/path", stored).ShouldBe("stored");
    }

    [Theory]
    [InlineData("https://evil.example/v1")]
    [InlineData("http://api.example.com/v1")]
    [InlineData("https://api.example.com:8443/v1")]
    public void ResolveKey_RefusesToSendTheStoredKeyToAnotherOrigin(string endpoint)
    {
        Should.Throw<AssistantModelKeyNeedsReentryException>(() => AssistantModelSettingsRules.ResolveKey(null, endpoint, new AssistantModelSettings { Endpoint = "https://api.example.com/v1", ApiKey = "stored" }));
    }

    [Fact]
    public void ResolveKey_WithNothingStored_IsNull()
    {
        AssistantModelSettingsRules.ResolveKey(null, "https://a.example", null).ShouldBeNull();
        AssistantModelSettingsRules.ResolveKey("", "https://a.example", new AssistantModelSettings { ApiKey = null }).ShouldBeNull();
    }

    [Theory]
    [InlineData(" https://a.example/v1/ ", "https://a.example/v1")]
    [InlineData(null, "")]
    public void Endpoint_IsTrimmed(string input, string expected)
    {
        AssistantModelSettingsRules.NormalizeEndpoint(input).ShouldBe(expected);
    }

    private static AssistantModelFormatDescriptor Format(bool keyRequired) => new()
    {
        Kind = "f",
        Fields = [new AssistantModelFieldDescriptor { Key = "endpoint", Required = true }, new AssistantModelFieldDescriptor { Key = "apiKey", Kind = AssistantModelFieldKind.Secret, Required = keyRequired }, new AssistantModelFieldDescriptor { Key = "model", Required = true }]
    };
}
