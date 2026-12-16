using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Message.Requests.Assistant;

namespace Squid.IntegrationTests.Services.Assistant;

/// <summary>
/// Integration tier on the real Postgres schema (the DbUp script, the entity mapping, the at-rest protector): the key is ciphertext in the row and never in
/// anything returned, an update without a key keeps it, enabling needs a passing test of exactly the saved settings, and the Mediator pipeline enforces
/// AdministerSystem. The model is a scripted client registered next to the real formats; nothing calls a provider.
/// </summary>
public class AssistantModelSettingsIntegrationTests : IntegrationTestBase<AssistantModelSettingsIntegrationTests>
{
    private const string Key = "test-key-not-real-77c1";
    private const string Endpoint = "https://api.example.com/v1";

    public AssistantModelSettingsIntegrationTests() : base("AssistantModelSettings", "squid_it_assistant_model", builder =>
    {
        builder.RegisterType<ScriptedClient>().As<IModelClient>().SingleInstance();
        builder.RegisterType<ScriptedContextProbe>().As<IAssistantContextProbe>().InstancePerLifetimeScope();
    })
    {
        Run<IRepository>(repository => repository.ExecuteDeleteAsync<AssistantModelSettings>(s => s.Id > 0)).GetAwaiter().GetResult();
    }

    private static UpdateAssistantModelSettingsCommand Update(bool enabled = false, string key = Key, string endpoint = Endpoint, string model = "m1") => new() { Enabled = enabled, Format = ScriptedClient.Name, Endpoint = endpoint, ApiKey = key, Model = model };

    private static TestAssistantModelConnectionCommand Test(string key = Key, string endpoint = Endpoint, string model = "m1") => new() { Format = ScriptedClient.Name, Endpoint = endpoint, ApiKey = key, Model = model };

    private Task<AssistantModelSettings> RawRowAsync() => Run<IRepository, AssistantModelSettings>(repository => repository.QueryNoTracking<AssistantModelSettings>(s => s.Id == 1).SingleAsync());

    [Fact]
    public async Task StatusReader_ReadsEnabledConcurrencyAndTested_WithoutTheKeyBeingOpened()
    {
        (await Run<IAssistantModelStatusReader, AssistantModelStatus>(r => r.GetAsync(CancellationToken.None))).ShouldBe(AssistantModelStatus.Off);

        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(new UpdateAssistantModelSettingsCommand { Format = ScriptedClient.Name, Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { MaxConcurrentRuns = 6 } }, CancellationToken.None));
        var untested = await Run<IAssistantModelStatusReader, AssistantModelStatus>(r => r.GetAsync(CancellationToken.None));

        await Run<IAssistantModelSettingsService>(s => s.TestAsync(Test(), CancellationToken.None));
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(new UpdateAssistantModelSettingsCommand { Enabled = true, Format = ScriptedClient.Name, Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { MaxConcurrentRuns = 6 } }, CancellationToken.None));
        var enabled = await Run<IAssistantModelStatusReader, AssistantModelStatus>(r => r.GetAsync(CancellationToken.None));

        untested.Enabled.ShouldBeFalse();
        untested.MaxConcurrent.ShouldBe(6);
        untested.Tested.ShouldBeFalse();
        untested.Available.ShouldBeFalse();
        enabled.Enabled.ShouldBeTrue();
        enabled.MaxConcurrent.ShouldBe(6);
        enabled.Tested.ShouldBeTrue();
        enabled.Available.ShouldBeTrue();
        (await RawRowAsync()).ApiKey.ShouldStartWith("SQUID_ENCRYPTED_V2:", customMessage: "the row stays ciphertext: the reader never needed the key");
    }

    [Fact]
    public async Task Availability_FollowsTheSettingsThroughTheMediator_ForAnyCallerWithoutAdministerSystem()
    {
        (await AvailableAsync()).ShouldBeFalse("nothing saved");

        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(), CancellationToken.None));
        (await AvailableAsync()).ShouldBeFalse("saved but off");

        await Run<IAssistantModelSettingsService>(s => s.TestAsync(Test(), CancellationToken.None));
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(enabled: true), CancellationToken.None));
        (await AvailableAsync()).ShouldBeTrue("on and tested");

        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(), CancellationToken.None));
        (await AvailableAsync()).ShouldBeFalse("switched off again");
    }

    // The built-in assistant follows the settings; "My computer" is on until an administrator switches it off, and needs no model connection at all.
    private Task<bool> AvailableAsync() => Run<IMediator, bool>(async m => (await m.RequestAsync<GetAssistantAvailabilityRequest, GetAssistantAvailabilityResponse>(new GetAssistantAvailabilityRequest(), CancellationToken.None)).Data.Builtin);

    private Task<Squid.Message.Models.Assistant.AssistantAvailabilityDto> AvailabilityAsync() => Run<IMediator, Squid.Message.Models.Assistant.AssistantAvailabilityDto>(async m => (await m.RequestAsync<GetAssistantAvailabilityRequest, GetAssistantAvailabilityResponse>(new GetAssistantAvailabilityRequest(), CancellationToken.None)).Data);

    private Task<AssistantEngineSettingsDto> SwitchAsync(bool allowed) => Run<IAssistantEngineSettingsService, AssistantEngineSettingsDto>(s => s.UpdateAsync(new UpdateAssistantEngineSettingsCommand { AllowLocalEngines = allowed }, CancellationToken.None));

    private Task<AssistantEngineSettingsDto> EngineSettingsAsync() => Run<IAssistantEngineSettingsService, AssistantEngineSettingsDto>(s => s.GetAsync(CancellationToken.None));

    [Fact]
    public async Task Availability_MyComputerNeedsNoModelConnection_AndTheAdministratorSwitchesItOff_WithNoModelEverSaved()
    {
        var nothingSaved = await AvailabilityAsync();

        (nothingSaved.Available, nothingSaved.Builtin, nothingSaved.LocalEngines).ShouldBe((false, false, true));
        (await EngineSettingsAsync()).AllowLocalEngines.ShouldBeTrue("nothing saved is on");
        (await SwitchAsync(false)).AllowLocalEngines.ShouldBeFalse();

        var off = await AvailabilityAsync();

        (off.Available, off.Builtin, off.LocalEngines).ShouldBe((false, false, false));
        (await Run<IRepository, bool>(async r => (await r.QueryNoTracking<AssistantModelSettings>(x => x.Id == 1).SingleAsync()).Enabled)).ShouldBeFalse("the row was created with everything else at its defaults");
        (await SwitchAsync(true)).AllowLocalEngines.ShouldBeTrue();
        (await AvailabilityAsync()).LocalEngines.ShouldBeTrue();
    }

    [Fact]
    public async Task SavingTheModelConnection_NeverTouchesTheEngineSwitch_AndTheOtherWayRound()
    {
        await SwitchAsync(false);
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(), CancellationToken.None));
        await Run<IAssistantModelSettingsService>(s => s.TestAsync(Test(), CancellationToken.None));
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(enabled: true), CancellationToken.None));

        (await EngineSettingsAsync()).AllowLocalEngines.ShouldBeFalse("saving the model connection left the switch where the administrator put it");

        var before = await RawRowAsync();

        await SwitchAsync(true);

        var after = await RawRowAsync();

        (after.Enabled, after.Format, after.Endpoint, after.Model, after.ApiKey, after.Options, after.TestedFingerprint).ShouldBe((before.Enabled, before.Format, before.Endpoint, before.Model, before.ApiKey, before.Options, before.TestedFingerprint), "the switch wrote only its own column");
        (await Run<IAssistantModelSettingsService, AssistantModelSettingsDto>(s => s.GetAsync(CancellationToken.None))).TestedSuccessfully.ShouldBeTrue();
        (await AvailableAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task AModelRowThatExistedBeforeTheColumn_IsOn()
    {
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(), CancellationToken.None));

        (await EngineSettingsAsync()).AllowLocalEngines.ShouldBeTrue();
    }

    [Fact]
    public async Task StatusReader_AnEnabledRowWithoutATestedFingerprint_IsNotAvailable()
    {
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(), CancellationToken.None));
        await Run<SquidDbContext>(db => db.Set<AssistantModelSettings>().Where(x => x.Id == 1).ExecuteUpdateAsync(x => x.SetProperty(y => y.Enabled, true).SetProperty(y => y.TestedFingerprint, (string)null)));

        var status = await Run<IAssistantModelStatusReader, AssistantModelStatus>(r => r.GetAsync(CancellationToken.None));

        status.Enabled.ShouldBeTrue();
        status.Available.ShouldBeFalse();
    }

    [Fact]
    public async Task Save_StoresTheKeyAsCiphertext_AndNothingReturnedCarriesIt()
    {
        var dto = await Run<IAssistantModelSettingsService, AssistantModelSettingsDto>(s => s.UpdateAsync(Update(), CancellationToken.None));
        var raw = await RawRowAsync();

        raw.ApiKey.ShouldStartWith("SQUID_ENCRYPTED_V2:", customMessage: "the persisted key must be an encryption envelope");
        raw.ApiKey.ShouldNotContain(Key);
        raw.Endpoint.ShouldBe(Endpoint);
        dto.ApiKeyConfigured.ShouldBeTrue();
        JsonSerializer.Serialize(dto).ShouldNotContain(Key);
        JsonSerializer.Serialize(await Run<IAssistantModelSettingsService, AssistantModelSettingsDto>(s => s.GetAsync(CancellationToken.None))).ShouldNotContain(Key);
    }

    [Fact]
    public async Task RoundTrip_ReadsEverythingBack_WithTheKeyDecryptedForTheProviderOnly()
    {
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(new UpdateAssistantModelSettingsCommand { Format = ScriptedClient.Name, Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { MaxSteps = 7, MaxConcurrentRuns = 2, MaxOutputTokens = 1000, MaxRunMinutes = 2 } }, CancellationToken.None));

        var dto = await Run<IAssistantModelSettingsService, AssistantModelSettingsDto>(s => s.GetAsync(CancellationToken.None));
        var stored = await Run<IAssistantModelDataProvider, AssistantModelSettings>(p => p.GetAsync(CancellationToken.None));

        (dto.Options.MaxSteps, dto.Options.MaxConcurrentRuns, dto.Options.MaxOutputTokens, dto.Options.MaxRunMinutes).ShouldBe((7, 2, 1000, 2));
        dto.Model.ShouldBe("m1");
        stored.ApiKey.ShouldBe(Key);
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private Task<string> RawOptionsAsync() => Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new Npgsql.NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT options::text FROM assistant_model_settings WHERE id = 1", connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });

    [Fact]
    public async Task TheOptions_AreStoredAsOneJsonDocument_OnlyWhatIsSet_AndReadBackExactly()
    {
        var extra = Json("{\"reasoning_effort\":\"high\",\"top_p\":null,\"thinking\":{\"type\":\"enabled\",\"budget_tokens\":8000}}");

        var saved = await Run<IAssistantModelSettingsService, AssistantModelSettingsDto>(s => s.UpdateAsync(new UpdateAssistantModelSettingsCommand { Format = ScriptedClient.Name, Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { MaxRunMinutes = 30, MaxSteps = 50, ExtraRequestFields = extra } }, CancellationToken.None));
        var read = await Run<IAssistantModelSettingsService, AssistantModelSettingsDto>(s => s.GetAsync(CancellationToken.None));

        System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(await RawOptionsAsync()), System.Text.Json.Nodes.JsonNode.Parse("{\"maxRunMinutes\":30,\"maxSteps\":50,\"extraRequestFields\":{\"reasoning_effort\":\"high\",\"top_p\":null,\"thinking\":{\"type\":\"enabled\",\"budget_tokens\":8000}}}")).ShouldBeTrue("one document, only what is set");
        read.Options.MaxRunMinutes.ShouldBe(30);
        read.Options.MaxSteps.ShouldBe(50);
        read.Options.MaxOutputTokens.ShouldBeNull();
        saved.Options.ExtraRequestFields.Value.GetProperty("top_p").ValueKind.ShouldBe(JsonValueKind.Null, "a null that removes a field survives the round trip");
    }

    [Fact]
    public async Task NothingSet_StoresAnEmptyDocument_AndReadsBackAllUnset()
    {
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(), CancellationToken.None));

        (await RawOptionsAsync()).ShouldBe("{}");
        (await Run<IAssistantModelSettingsService, AssistantModelSettingsDto>(s => s.GetAsync(CancellationToken.None))).Options.ShouldBeEquivalentTo(new AssistantModelOptions());
    }

    [Fact]
    public async Task TheOldColumns_AreLeftAlone_ByTheCurrentVersion()
    {
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(new UpdateAssistantModelSettingsCommand { Format = ScriptedClient.Name, Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { MaxSteps = 7, MaxConcurrentRuns = 4 } }, CancellationToken.None));

        var legacy = await Run<SquidDbContext, string>(async db =>
        {
            await using var connection = new Npgsql.NpgsqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand("SELECT concat_ws(',', max_concurrent_conversations, max_turns_per_run, max_output_tokens_per_turn, max_run_duration_seconds) FROM assistant_model_settings", connection);

            return (await command.ExecuteScalarAsync())?.ToString();
        });

        legacy.ShouldBe("3,25,4096,300", "the previous version's columns keep their defaults, so a replica of it still runs");
    }

    [Fact]
    public async Task InvalidOptions_AreRefused_WithTheLabelAndRange_AndNothingIsSaved()
    {
        var ex = await Should.ThrowAsync<AssistantModelSettingsInvalidException>(() => Run<IAssistantModelSettingsService>(s => s.UpdateAsync(new UpdateAssistantModelSettingsCommand { Format = ScriptedClient.Name, Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { MaxSteps = 5000, ExtraRequestFields = Json("{\"model\":\"other\"}") } }, CancellationToken.None)));

        ex.Message.ShouldContain("Max model calls per run");
        ex.Message.ShouldContain("between 1 and 1000");
        ex.Message.ShouldContain("\"model\"");
        (await Run<IRepository, int>(r => r.QueryNoTracking<AssistantModelSettings>(x => x.Id == 1).CountAsync())).ShouldBe(0);
    }

    [Fact]
    public async Task TheStatusReader_ResolvesTheLimitsFromTheDocument_WithoutTheKeyBeingOpened()
    {
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(new UpdateAssistantModelSettingsCommand { Format = ScriptedClient.Name, Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { MaxRunMinutes = 15, ContextWindowTokens = 32_000 } }, CancellationToken.None));

        var status = await Run<IAssistantModelStatusReader, AssistantModelStatus>(r => r.GetAsync(CancellationToken.None));

        status.Limits.MaxRunDuration.ShouldBe(TimeSpan.FromMinutes(15));
        status.Limits.ContextWindowTokens.ShouldBe(32_000);
        status.Limits.MaxSteps.ShouldBe(200, "unset means the default");
        (await RawRowAsync()).ApiKey.ShouldStartWith("SQUID_ENCRYPTED_V2:");
    }

    [Fact]
    public async Task ExtraFields_ArePartOfWhatWasTested_SoEnablingNeedsATestWithTheSameOnes()
    {
        var extra = Json("{\"reasoning_effort\":\"high\",\"top_p\":null}"); // jsonb stores the shorter name first: the stored text is in another order than the one tested
        var other = Json("{\"reasoning_effort\":\"low\"}");

        await Run<IAssistantModelSettingsService>(s => s.TestAsync(new TestAssistantModelConnectionCommand { Format = ScriptedClient.Name, Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { ExtraRequestFields = extra } }, CancellationToken.None));

        UpdateAssistantModelSettingsCommand Enable(JsonElement? fields, bool enabled = true) => new() { Enabled = enabled, Format = ScriptedClient.Name, Endpoint = Endpoint, ApiKey = Key, Model = "m1", Options = new AssistantModelOptions { ExtraRequestFields = fields } };

        await Should.ThrowAsync<AssistantModelNotTestedException>(() => Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Enable(null), CancellationToken.None)));
        await Should.ThrowAsync<AssistantModelNotTestedException>(() => Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Enable(other), CancellationToken.None)));

        var enabled = await Run<IAssistantModelSettingsService, AssistantModelSettingsDto>(s => s.UpdateAsync(Enable(extra), CancellationToken.None));

        enabled.Enabled.ShouldBeTrue();
        enabled.TestedSuccessfully.ShouldBeTrue();

        var changed = await Run<IAssistantModelSettingsService, AssistantModelSettingsDto>(s => s.UpdateAsync(Enable(other, enabled: false), CancellationToken.None));

        changed.TestedSuccessfully.ShouldBeFalse("the saved extra fields are no longer what the last test checked");
    }

    [Fact]
    public async Task TheFormatsEndpoint_ListsTheOptionsADescribedForm_ForEveryFormat()
    {
        var formats = await Run<IMediator, ListAssistantModelFormatsResponse>(m => m.RequestAsync<ListAssistantModelFormatsRequest, ListAssistantModelFormatsResponse>(new ListAssistantModelFormatsRequest()));

        formats.Data.Items.Where(f => f.Kind is "openai-chat" or "anthropic").ShouldAllBe(f => f.Options.Select(o => o.Key).SequenceEqual(AssistantModelOptionCatalog.All.Select(d => d.Key)));
    }

    [Fact]
    public async Task UpdateWithoutAKey_KeepsTheStoredKey_AndAnotherHostIsRefused()
    {
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(), CancellationToken.None));
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(key: null, model: "m2"), CancellationToken.None));

        (await Run<IAssistantModelDataProvider, AssistantModelSettings>(p => p.GetAsync(CancellationToken.None))).ApiKey.ShouldBe(Key);

        await Should.ThrowAsync<AssistantModelKeyNeedsReentryException>(() => Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(key: null, endpoint: "https://evil.example/v1"), CancellationToken.None)));
        (await RawRowAsync()).Endpoint.ShouldBe(Endpoint);
    }

    [Fact]
    public async Task Enable_IsRefusedWithoutAMatchingPassingTest_AndAllowedAfterOne()
    {
        await Should.ThrowAsync<AssistantModelNotTestedException>(() => Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(enabled: true), CancellationToken.None)));

        (await Run<IAssistantModelSettingsService, AssistantModelConnectionTestResult>(s => s.TestAsync(Test(), CancellationToken.None))).Passed.ShouldBeTrue();

        var raw = await RawRowAsync();

        raw.TestedFingerprint.ShouldStartWith("SQUID_ENCRYPTED_V2:", customMessage: "the fingerprint is encrypted too, so the row holds no verifiable hash of the key");

        var dto = await Run<IAssistantModelSettingsService, AssistantModelSettingsDto>(s => s.UpdateAsync(Update(enabled: true), CancellationToken.None));

        dto.Enabled.ShouldBeTrue();
        dto.TestedSuccessfully.ShouldBeTrue();

        await Should.ThrowAsync<AssistantModelNotTestedException>(() => Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(enabled: true, model: "m2"), CancellationToken.None)));
    }

    [Fact]
    public async Task ASaveDoesNotClearAPassedTest_AndATestDoesNotChangeTheSettings()
    {
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(), CancellationToken.None));
        await Run<IAssistantModelSettingsService>(s => s.TestAsync(Test(), CancellationToken.None));
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(Update(model: "m1"), CancellationToken.None));

        (await Run<IAssistantModelSettingsService, AssistantModelSettingsDto>(s => s.GetAsync(CancellationToken.None))).TestedSuccessfully.ShouldBeTrue();

        await Run<IAssistantModelSettingsService>(s => s.TestAsync(Test(model: "other"), CancellationToken.None));

        (await RawRowAsync()).Model.ShouldBe("m1");
    }

    [Fact]
    public async Task Seam_BothRealFormatsAreDiscoveredByTheContainerScan()
    {
        await Run<IModelClientRegistry>(registry =>
        {
            registry.All.Select(c => c.Kind).ShouldContain("openai-chat");
            registry.All.Select(c => c.Kind).ShouldContain("anthropic");

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Seam_TheMediatorPipelineReachesTheHandlers_AndAdministerSystemIsEnforced()
    {
        var formats = await Run<IMediator, ListAssistantModelFormatsResponse>(m => m.RequestAsync<ListAssistantModelFormatsRequest, ListAssistantModelFormatsResponse>(new ListAssistantModelFormatsRequest()));

        formats.Data.Items.Select(f => f.Kind).ShouldContain("anthropic");

        var saved = await Run<IMediator, UpdateAssistantModelSettingsResponse>(m => m.SendAsync<UpdateAssistantModelSettingsCommand, UpdateAssistantModelSettingsResponse>(Update()));

        saved.Data.Model.ShouldBe("m1");

        await Should.ThrowAsync<PermissionDeniedException>(() => Run<IMediator, GetAssistantModelSettingsResponse>(m => m.RequestAsync<GetAssistantModelSettingsRequest, GetAssistantModelSettingsResponse>(new GetAssistantModelSettingsRequest()), builder => builder.RegisterInstance<ICurrentUser>(new Unprivileged()).SingleInstance()));
        await Should.ThrowAsync<PermissionDeniedException>(() => Run<IMediator, UpdateAssistantModelSettingsResponse>(m => m.SendAsync<UpdateAssistantModelSettingsCommand, UpdateAssistantModelSettingsResponse>(Update(model: "hijack")), builder => builder.RegisterInstance<ICurrentUser>(new Unprivileged()).SingleInstance()));
        await Should.ThrowAsync<PermissionDeniedException>(() => Run<IMediator, TestAssistantModelConnectionResponse>(m => m.SendAsync<TestAssistantModelConnectionCommand, TestAssistantModelConnectionResponse>(Test()), builder => builder.RegisterInstance<ICurrentUser>(new Unprivileged()).SingleInstance()));
        await Should.ThrowAsync<PermissionDeniedException>(() => Run<IMediator, ListAssistantModelFormatsResponse>(m => m.RequestAsync<ListAssistantModelFormatsRequest, ListAssistantModelFormatsResponse>(new ListAssistantModelFormatsRequest()), builder => builder.RegisterInstance<ICurrentUser>(new Unprivileged()).SingleInstance()));

        (await RawRowAsync()).Model.ShouldBe("m1");
    }

    private sealed class Unprivileged : ICurrentUser
    {
        public int? Id => 424242;
        public string Name => "nobody";
        public bool IsInternal => false;
    }

    /// <summary>A format that always calls the probe tool, so a test passes without a provider.</summary>
    public sealed class ScriptedClient : IModelClient
    {
        public const string Name = "scripted";

        public string Kind => Name;

        public AssistantModelFormatDescriptor Describe() => new() { Kind = Name, DisplayName = Name, Fields = [new AssistantModelFieldDescriptor { Key = "endpoint", Required = true }, new AssistantModelFieldDescriptor { Key = "apiKey", Required = true }, new AssistantModelFieldDescriptor { Key = "model", Required = true }] };

        public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelConnection connection, ModelRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();

            var call = new ModelToolCall("c1", "echo", "{\"text\":\"ping\"}");

            yield return new ModelToolCallCompleted(call);
            yield return new ModelFinished(ModelMessage.FromAssistant(null, [call]), Squid.Message.Enums.Assistant.ModelStopReason.ToolUse, new ModelUsage(1, 1));
        }
    }

    /// <summary>The host's context probe stands in with a result that always reads: this tier has no tools, only the settings and the database.</summary>
    public sealed class ScriptedContextProbe : IAssistantContextProbe
    {
        public Task<ContextProbeResult> ReadAsync(CancellationToken ct) => Task.FromResult(new ContextProbeResult(true, "{}", null));
    }
}
