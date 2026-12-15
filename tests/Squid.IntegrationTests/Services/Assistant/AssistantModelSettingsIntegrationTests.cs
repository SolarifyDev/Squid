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

        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(new UpdateAssistantModelSettingsCommand { Format = ScriptedClient.Name, Endpoint = Endpoint, ApiKey = Key, Model = "m1", Limits = new AssistantModelLimits { MaxConcurrentConversations = 6 } }, CancellationToken.None));
        var untested = await Run<IAssistantModelStatusReader, AssistantModelStatus>(r => r.GetAsync(CancellationToken.None));

        await Run<IAssistantModelSettingsService>(s => s.TestAsync(Test(), CancellationToken.None));
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(new UpdateAssistantModelSettingsCommand { Enabled = true, Format = ScriptedClient.Name, Endpoint = Endpoint, ApiKey = Key, Model = "m1", Limits = new AssistantModelLimits { MaxConcurrentConversations = 6 } }, CancellationToken.None));
        var enabled = await Run<IAssistantModelStatusReader, AssistantModelStatus>(r => r.GetAsync(CancellationToken.None));

        untested.ShouldBe(new AssistantModelStatus(false, 6, false));
        untested.Available.ShouldBeFalse();
        enabled.ShouldBe(new AssistantModelStatus(true, 6, true));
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

    private Task<bool> AvailableAsync() => Run<IMediator, bool>(async m => (await m.RequestAsync<GetAssistantAvailabilityRequest, GetAssistantAvailabilityResponse>(new GetAssistantAvailabilityRequest(), CancellationToken.None)).Data.Available);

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
        await Run<IAssistantModelSettingsService>(s => s.UpdateAsync(new UpdateAssistantModelSettingsCommand { Format = ScriptedClient.Name, Endpoint = Endpoint, ApiKey = Key, Model = "m1", Limits = new AssistantModelLimits { MaxTurnsPerRun = 7, MaxConcurrentConversations = 2, MaxOutputTokensPerTurn = 1000, MaxRunDurationSeconds = 120 } }, CancellationToken.None));

        var dto = await Run<IAssistantModelSettingsService, AssistantModelSettingsDto>(s => s.GetAsync(CancellationToken.None));
        var stored = await Run<IAssistantModelDataProvider, AssistantModelSettings>(p => p.GetAsync(CancellationToken.None));

        (dto.Limits.MaxTurnsPerRun, dto.Limits.MaxConcurrentConversations, dto.Limits.MaxOutputTokensPerTurn, dto.Limits.MaxRunDurationSeconds).ShouldBe((7, 2, 1000, 120));
        dto.Model.ShouldBe("m1");
        stored.ApiKey.ShouldBe(Key);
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
