using System.Linq;
using System.Text.Json;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Squid.Message.Commands.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Settings;

public class AssistantModelSettingsServiceTests
{
    private const string Key = "test-key-not-real";
    private const string Endpoint = "https://api.example.com/v1";

    private readonly FakeAssistantModelDataProvider _data = new();
    private readonly FakeModelClient _client = new("needs-key", FakeModelClient.CallsEcho);
    private readonly FakeModelClient _silent = new("silent", FakeModelClient.OnlyText);
    private readonly AssistantModelSettingsService _service;

    public AssistantModelSettingsServiceTests()
    {
        _service = new AssistantModelSettingsService(_data, new ModelClientRegistry([_client, _silent]), new AssistantModelConnectionTester(new FakeContextProbe()));
    }

    private static UpdateAssistantModelSettingsCommand Update(bool enabled = false, string format = "needs-key", string endpoint = Endpoint, string key = Key, string model = "m1") => new() { Enabled = enabled, Format = format, Endpoint = endpoint, ApiKey = key, Model = model };

    private static TestAssistantModelConnectionCommand Test(string format = "needs-key", string endpoint = Endpoint, string key = Key, string model = "m1") => new() { Format = format, Endpoint = endpoint, ApiKey = key, Model = model };

    [Fact]
    public async Task NothingSaved_ReadsTheCodeDefaults()
    {
        var dto = await _service.GetAsync(CancellationToken.None);

        dto.Enabled.ShouldBeFalse();
        dto.ApiKeyConfigured.ShouldBeFalse();
        dto.TestedSuccessfully.ShouldBeFalse();
        dto.Format.ShouldBe("openai-chat");
        dto.Options.ShouldBeEquivalentTo(new AssistantModelOptions(), "nothing saved: every option is unset, which means its default");
    }

    [Fact]
    public async Task Update_SavesNormalized_AndTheReadNeverCarriesTheKey()
    {
        var dto = await _service.UpdateAsync(Update(endpoint: "  https://api.example.com/v1/ ", model: " m1 "), CancellationToken.None);

        dto.Endpoint.ShouldBe(Endpoint);
        dto.Model.ShouldBe("m1");
        dto.ApiKeyConfigured.ShouldBeTrue();
        JsonSerializer.Serialize(dto).ShouldNotContain(Key);
        JsonSerializer.Serialize(await _service.GetAsync(CancellationToken.None)).ShouldNotContain(Key);
        _data.Row.ApiKey.ShouldBe(Key, "the data provider owns encryption; the service hands it the effective key");
    }

    [Fact]
    public async Task Update_WithoutAKey_KeepsTheStoredOne()
    {
        await _service.UpdateAsync(Update(), CancellationToken.None);
        await _service.UpdateAsync(Update(key: null, model: "m2"), CancellationToken.None);

        _data.Row.ApiKey.ShouldBe(Key);
        _data.Row.Model.ShouldBe("m2");
    }

    [Fact]
    public async Task Update_WithoutAKey_ToAnotherHost_IsRefused_AndChangesNothing()
    {
        await _service.UpdateAsync(Update(), CancellationToken.None);

        await Should.ThrowAsync<AssistantModelKeyNeedsReentryException>(() => _service.UpdateAsync(Update(endpoint: "https://evil.example/v1", key: null), CancellationToken.None));

        _data.Row.Endpoint.ShouldBe(Endpoint);
    }

    [Fact]
    public async Task Update_WithAnotherKey_ReplacesIt()
    {
        await _service.UpdateAsync(Update(), CancellationToken.None);
        await _service.UpdateAsync(Update(key: "other-key-not-real"), CancellationToken.None);

        _data.Row.ApiKey.ShouldBe("other-key-not-real");
    }

    [Fact]
    public async Task Update_Invalid_ListsEveryProblem()
    {
        var ex = await Should.ThrowAsync<AssistantModelSettingsInvalidException>(() => _service.UpdateAsync(Update(endpoint: "nope", key: null, model: ""), CancellationToken.None));

        ex.Problems.Count.ShouldBe(3);
        _data.Row.ShouldBeNull();
    }

    [Fact]
    public async Task Update_UnknownFormat_IsRefused()
    {
        await Should.ThrowAsync<AssistantModelFormatNotFoundException>(() => _service.UpdateAsync(Update(format: "nope"), CancellationToken.None));
    }

    [Fact]
    public async Task Enabling_WithoutAPassingTest_IsRefused()
    {
        await Should.ThrowAsync<AssistantModelNotTestedException>(() => _service.UpdateAsync(Update(enabled: true), CancellationToken.None));

        _data.Row.ShouldBeNull();
    }

    [Fact]
    public async Task Enabling_AfterAPassingTestOfTheSameConfig_IsAllowed_AndReadsAsTested()
    {
        (await _service.TestAsync(Test(), CancellationToken.None)).Passed.ShouldBeTrue();

        var dto = await _service.UpdateAsync(Update(enabled: true), CancellationToken.None);

        dto.Enabled.ShouldBeTrue();
        dto.TestedSuccessfully.ShouldBeTrue();
        dto.LastTestedDate.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("endpoint")]
    [InlineData("model")]
    [InlineData("key")]
    [InlineData("format")]
    public async Task ChangingAnyTestedPart_InvalidatesTheTest(string changed)
    {
        await _service.TestAsync(Test(), CancellationToken.None);

        var command = changed switch
        {
            "endpoint" => Update(enabled: true, endpoint: "https://api2.example.com/v1"),
            "model" => Update(enabled: true, model: "m2"),
            "key" => Update(enabled: true, key: "other-key-not-real"),
            _ => Update(enabled: true, format: "silent")
        };

        await Should.ThrowAsync<AssistantModelNotTestedException>(() => _service.UpdateAsync(command, CancellationToken.None));
    }

    [Fact]
    public async Task SavingDisabled_NeedsNoTest_AndSavedSettingsThatDifferFromTheTestedOnesReadAsUntested()
    {
        await _service.TestAsync(Test(), CancellationToken.None);

        var dto = await _service.UpdateAsync(Update(model: "m2"), CancellationToken.None);

        dto.TestedSuccessfully.ShouldBeFalse();
    }

    [Fact]
    public async Task ASavedPassingConfig_ThatIsThenChangedAndSavedDisabled_CannotBeReEnabledWithoutATest()
    {
        await _service.TestAsync(Test(), CancellationToken.None);
        await _service.UpdateAsync(Update(enabled: true), CancellationToken.None);
        await _service.UpdateAsync(Update(enabled: false, model: "m2"), CancellationToken.None);

        await Should.ThrowAsync<AssistantModelNotTestedException>(() => _service.UpdateAsync(Update(enabled: true, model: "m2"), CancellationToken.None));
    }

    [Fact]
    public async Task Test_WithoutAKey_UsesTheStoredKey_ForTheSameOrigin()
    {
        await _service.UpdateAsync(Update(), CancellationToken.None);
        await _service.TestAsync(Test(key: null, model: "m2"), CancellationToken.None);

        _client.Connections.First().ApiKey.ShouldBe(Key);
        _client.Connections.First().Model.ShouldBe("m2");
    }

    [Fact]
    public async Task Test_WithoutAKey_ForAnotherHost_NeverSendsTheStoredKeyThere()
    {
        await _service.UpdateAsync(Update(), CancellationToken.None);

        await Should.ThrowAsync<AssistantModelKeyNeedsReentryException>(() => _service.TestAsync(Test(endpoint: "https://evil.example/v1", key: null), CancellationToken.None));

        _client.Connections.ShouldBeEmpty();
    }

    [Fact]
    public async Task Test_ThatFails_RecordsNothing()
    {
        var result = await _service.TestAsync(Test(format: "silent", key: null), CancellationToken.None);

        result.Passed.ShouldBeFalse();
        _data.Row.ShouldBeNull();
    }

    [Fact]
    public async Task Test_NeverWaitsMoreThanFiveMinutesPerRequest_WhateverTheRunTimeLimitIs()
    {
        await _service.UpdateAsync(new UpdateAssistantModelSettingsCommand { Format = "needs-key", Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { MaxRunMinutes = 600 } }, CancellationToken.None);
        await _service.TestAsync(Test(), CancellationToken.None);

        _client.Connections.First().RequestTimeout.ShouldBe(TimeSpan.FromSeconds(AssistantModelSettingsService.MaxTestSeconds));
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public async Task Test_SendsTheExtraFieldsAndTheOutputLimitOfTheOptionsItIsGiven_WithoutSavingThem()
    {
        var options = new AssistantModelOptions { MaxOutputTokens = 1500, ExtraRequestFields = Json("{\"reasoning_effort\":\"high\"}") };

        await _service.TestAsync(new TestAssistantModelConnectionCommand { Format = "needs-key", Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = options }, CancellationToken.None);

        _client.Connections.ShouldNotBeEmpty();
        _client.Connections.ShouldAllBe(c => c.MaxOutputTokens == 1500 && c.ExtraRequestFields["reasoning_effort"].GetValue<string>() == "high");
        _data.Row.Options.ShouldNotContain("reasoning_effort", Case.Sensitive);
    }

    [Fact]
    public async Task Test_WithoutOptions_UsesTheSavedOnes()
    {
        await _service.UpdateAsync(new UpdateAssistantModelSettingsCommand { Format = "needs-key", Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { MaxOutputTokens = 900, ExtraRequestFields = Json("{\"top_p\":0.5}") } }, CancellationToken.None);
        await _service.TestAsync(Test(), CancellationToken.None);

        _client.Connections.ShouldAllBe(c => c.MaxOutputTokens == 900 && c.ExtraRequestFields["top_p"].GetValue<double>() == 0.5);
    }

    [Fact]
    public async Task Test_RefusesInvalidOptions_BeforeAnythingIsSentToTheModel()
    {
        var ex = await Should.ThrowAsync<AssistantModelSettingsInvalidException>(() => _service.TestAsync(new TestAssistantModelConnectionCommand { Format = "needs-key", Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { ExtraRequestFields = Json("{\"tools\":[]}") } }, CancellationToken.None));

        ex.Message.ShouldContain("\"tools\"");
        _client.Connections.ShouldBeEmpty();
    }

    [Fact]
    public async Task Update_StoresTheOptionsAsOneDocument_AndReadsThemBack()
    {
        var dto = await _service.UpdateAsync(new UpdateAssistantModelSettingsCommand { Format = "needs-key", Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { MaxSteps = 9, ExtraRequestFields = Json("{ \"a\" : null }") } }, CancellationToken.None);

        _data.Row.Options.ShouldBe("{\"maxSteps\":9,\"extraRequestFields\":{\"a\":null}}");
        dto.Options.MaxSteps.ShouldBe(9);
        dto.Options.ExtraRequestFields.Value.GetRawText().ShouldBe("{\"a\":null}");
    }

    [Fact]
    public async Task Update_RefusesInvalidOptions_WithTheirLabels_AndSavesNothing()
    {
        var ex = await Should.ThrowAsync<AssistantModelSettingsInvalidException>(() => _service.UpdateAsync(new UpdateAssistantModelSettingsCommand { Format = "needs-key", Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { MaxConcurrentRuns = 101, ContextWindowTokens = 100 } }, CancellationToken.None));

        ex.Message.ShouldContain("Max concurrent runs (per replica)");
        ex.Message.ShouldContain("Context window (tokens)");
        _data.Row.ShouldBeNull();
    }

    private sealed class FormatPage : Squid.Message.Requests.PagedRequest
    {
    }

    [Fact]
    public void Formats_AreListedWithTheirFields()
    {
        var page = _service.DescribeFormatPage(new FormatPage { Skip = 0, Take = 1 });

        page.TotalCount.ShouldBe(2);
        page.Items.Select(f => f.Kind).ShouldBe(["needs-key"]);
    }
}
