using System.Linq;
using Shouldly;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.E2ETests.Routing.Feeds;
using Xunit;
using static Squid.E2ETests.Assistant.AssistantTestSupport;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// High fidelity: models that think, over HTTP through the real API host (authentication, Mediator pipeline, the hosted run worker, the real tool executor) on a real isolated Postgres, against a real Kestrel stub that refuses what
/// Anthropic and DeepSeek refuse: a tool-use turn whose thinking is not sent back is a 400, so a run only completes if the thinking state was stored and replayed. Also: prompt caching on the wire, the same tools and system prompt
/// on every call, tool arguments that are not JSON, the output-limit swap, a connection test that waits longer than a minute, and a cancelled browser request that stops it.
/// </summary>
[Trait("Category", "AssistantE2E")]
public class AssistantProviderBehaviourE2ETests : IClassFixture<ApiHostE2EFixture<AssistantProviderBehaviourE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/assistant-conversations";
    private const string Settings = "/api/v2/assistant-model-settings";

    private readonly ApiHostE2EFixture<AssistantProviderBehaviourE2ETests> _fixture;

    private RoutingCaller _administrator;
    private RoutingCaller _person;
    private ProviderBehaviourStub _stub;

    public AssistantProviderBehaviourE2ETests(ApiHostE2EFixture<AssistantProviderBehaviourE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _administrator = await PackageCallers.AdministratorAsync(_fixture);
        _person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        _stub = await ProviderBehaviourStub.StartAsync();
    }

    public async Task DisposeAsync() => await _stub.DisposeAsync();

    private string Endpoint(string format) => format == "anthropic" ? _stub.Root : $"{_stub.Root}/v1";

    private object Form(string format, object options = null) => new { format, endpoint = Endpoint(format), apiKey = ProviderBehaviourStub.Key, model = "stub-thinker", options };

    // Switched on through the real test-then-save flow, so the connection test itself has to pass against a model that thinks.
    private async Task EnableAsync(string format, object options = null)
    {
        options ??= new { maxConcurrentRuns = 3, maxSteps = 10, maxOutputTokens = 1024 };

        var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Settings}/connection-tests", Form(format, options));

        tested.Data!["passed"]!.GetValue<bool>().ShouldBeTrue(tested.Raw);

        var saved = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, Settings, new { enabled = true, format, endpoint = Endpoint(format), apiKey = ProviderBehaviourStub.Key, model = "stub-thinker", options });

        saved.Status.ShouldBe(HttpStatusCode.OK, saved.Raw);

        lock (_stub.Bodies) _stub.Bodies.Clear();
        lock (_stub.Statuses) _stub.Statuses.Clear();
    }

    private async Task<(string ConversationId, JsonNode Run)> RunAsync(string text = "what can you see")
    {
        var created = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = 1 });
        var conversation = created.Data!["id"]!.GetValue<string>();
        var sent = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text });
        var runId = sent.Data!["run"]!["id"]!.GetValue<string>();

        for (var i = 0; i < 300; i++)
        {
            var run = (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversation}/runs/{runId}")).Data!;

            if (run["status"]!.GetValue<string>() is "Completed" or "Failed" or "Cancelled") return (conversation, run);

            await Task.Delay(100);
        }

        throw new TimeoutException($"The run {runId} did not end within 30s. Check assistant_run and assistant_event of the test database.");
    }

    private async Task<string> ConversationRawAsync(string conversation) => (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversation}")).Raw;

    // ── A model that thinks ─────────────────────────────────────────────────

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task AModelThatRefusesATurnWithoutItsThinking_CompletesTheRun_BecauseTheStateWasStoredAndReplayed_AndNeverReachesThePerson(string format)
    {
        await EnableAsync(format);

        var (conversation, run) = await RunAsync();

        run["status"]!.GetValue<string>().ShouldBe("Completed", run.ToJsonString());
        _stub.Statuses.ShouldAllBe(s => s == 200, "no request was refused: every replay carried the thinking back");
        _stub.Bodies.Count.ShouldBe(2);

        var replayed = _stub.Bodies[1]!.ToJsonString();

        replayed.ShouldContain(format == "anthropic" ? ProviderBehaviourStub.Signature : ProviderBehaviourStub.ReasoningCanary);

        var shown = await ConversationRawAsync(conversation);

        shown.ShouldContain("All done.");
        shown.ShouldNotContain(ProviderBehaviourStub.Signature);
        shown.ShouldNotContain(ProviderBehaviourStub.ThinkingCanary);
        shown.ShouldNotContain(ProviderBehaviourStub.ReasoningCanary);

        var stored = await ScalarAsync(_fixture, $"SELECT count(*) FROM assistant_message WHERE content_json LIKE '%{(format == "anthropic" ? ProviderBehaviourStub.Signature : ProviderBehaviourStub.ReasoningCanary)}%'");

        int.Parse(stored!).ShouldBeGreaterThanOrEqualTo(1, "the state is saved with the message");
    }

    [Theory]
    [InlineData("openai-chat", "reasoning_content")]
    [InlineData("anthropic", "thinking")]
    public async Task TheStub_RefusesATurnWhoseThinkingWasNotSentBack_SoTheTestAboveProvesTheReplay(string format, string _)
    {
        using var client = new HttpClient();
        var anthropic = format == "anthropic";
        var body = anthropic
            ? "{\"model\":\"m\",\"messages\":[{\"role\":\"user\",\"content\":\"go\"},{\"role\":\"assistant\",\"content\":[{\"type\":\"tool_use\",\"id\":\"t\",\"name\":\"echo\",\"input\":{}}]},{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"t\",\"content\":\"x\"}]}],\"tools\":[{\"name\":\"echo\"}]}"
            : "{\"model\":\"m\",\"messages\":[{\"role\":\"user\",\"content\":\"go\"},{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"c\",\"type\":\"function\",\"function\":{\"name\":\"echo\",\"arguments\":\"{}\"}}]},{\"role\":\"tool\",\"tool_call_id\":\"c\",\"content\":\"x\"}],\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"echo\"}}]}";
        using var request = new HttpRequestMessage(HttpMethod.Post, anthropic ? $"{_stub.Root}/v1/messages" : $"{_stub.Root}/v1/chat/completions") { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        if (anthropic) request.Headers.Add("x-api-key", ProviderBehaviourStub.Key);
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ProviderBehaviourStub.Key);

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("openai-chat", 200L, 40L)]
    [InlineData("anthropic", 610L, 34L)]
    public async Task TheStoredUsage_CountsAllInputTokens_CacheReadsAndWritesIncluded(string format, long input, long output)
    {
        await EnableAsync(format);

        var (_, run) = await RunAsync();

        run["inputTokens"]!.GetValue<long>().ShouldBe(input, "Anthropic: input_tokens 5 + cache writes 100 + cache reads 200, twice; DeepSeek: prompt_tokens 100, twice");
        run["outputTokens"]!.GetValue<long>().ShouldBe(output);
    }

    // ── Caching and the stable prefix ───────────────────────────────────────

    [Fact]
    public async Task AnthropicRequests_AskForCaching_AndAGatewayThatRejectsTheFieldCanDropItThroughTheExtraRequestFields()
    {
        await EnableAsync("anthropic");
        await RunAsync();

        _stub.Bodies.ShouldAllBe(b => b!["cache_control"]!["type"]!.GetValue<string>() == "ephemeral");

        await EnableAsync("anthropic", new { maxConcurrentRuns = 3, maxSteps = 10, extraRequestFields = new { cache_control = (string)null } });
        await RunAsync();

        _stub.Bodies.ShouldAllBe(b => !b!.AsObject().ContainsKey("cache_control"));
    }

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task ToolsAndSystemPrompt_AreByteIdentical_BetweenTheTwoRequestsOfOneRun(string format)
    {
        await EnableAsync(format);
        await RunAsync();

        var first = _stub.Bodies[0]!;
        var second = _stub.Bodies[1]!;

        first["tools"]!.ToJsonString().ShouldBe(second["tools"]!.ToJsonString());

        if (format == "anthropic") first["system"]!.ToJsonString().ShouldBe(second["system"]!.ToJsonString());
        else first["messages"]![0]!.ToJsonString().ShouldBe(second["messages"]![0]!.ToJsonString());

        first["tools"]!.AsArray().Count.ShouldBeGreaterThan(10, "the real tool list of the host");
    }

    // ── Tool arguments that are not JSON ────────────────────────────────────

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task ToolArgumentsThatAreNotJson_DoNotEndTheRun_TheModelIsToldAndTheStoredArgumentsAreAnEmptyObject(string format)
    {
        await EnableAsync(format);

        _stub.ArgumentsOverride = "{\"keyword\":";

        try
        {
            var (conversation, run) = await RunAsync();

            run["status"]!.GetValue<string>().ShouldBe("Completed", run.ToJsonString());

            var second = _stub.Bodies[1]!.ToJsonString();

            second.ShouldContain("not valid JSON");

            var detail = JsonNode.Parse(await ConversationRawAsync(conversation))!["data"]!;

            detail["messages"]![1]!["toolCalls"]![0]!["argumentsJson"]!.GetValue<string>().ShouldBe("{}");
            detail["messages"]![2]!["isError"]!.GetValue<bool>().ShouldBeTrue();
        }
        finally
        {
            _stub.ArgumentsOverride = null;
        }
    }

    // ── The output limit ────────────────────────────────────────────────────

    [Fact]
    public async Task ForAnOpenAiReasoningModel_TheExtraRequestFields_SwapMaxTokensForMaxCompletionTokens_OnTheWire()
    {
        await EnableAsync("openai-chat", new { maxConcurrentRuns = 3, maxSteps = 10, maxOutputTokens = 1024, extraRequestFields = new { max_tokens = (string)null, max_completion_tokens = 1024 } });
        await RunAsync();

        _stub.Bodies.ShouldAllBe(b => !b!.AsObject().ContainsKey("max_tokens") && b["max_completion_tokens"]!.GetValue<int>() == 1024);
    }

    // ── The connection test ─────────────────────────────────────────────────

    [Theory]
    [InlineData("anthropic")]
    public async Task AModelThatQueuesLongerThanAMinute_StillPassesTheConnectionTest(string format)
    {
        _stub.FirstRequestDelay = TimeSpan.FromSeconds(65);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Settings}/connection-tests", Form(format));

        tested.Data!["passed"]!.GetValue<bool>().ShouldBeTrue($"after {clock.Elapsed.TotalSeconds:F0}s: {tested.Raw}");
        clock.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(60), "the first request really was held for over a minute");
    }

    [Fact]
    public async Task ACancelledBrowserRequest_StopsTheTest_TheRequestToTheModelIsCutOff()
    {
        _stub.FirstRequestDelay = TimeSpan.FromSeconds(120);

        using var cts = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Settings}/connection-tests") { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(Form("anthropic")), Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _administrator.Jwt);
        request.Headers.Add("X-Space-Id", "1");

        var sending = _fixture.Client.SendAsync(request, cts.Token);

        await WaitAsync(() => _stub.Bodies.Count == 1, "the stub received the model request");

        cts.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => sending);
        await WaitAsync(() => _stub.Aborted == 1, "the stub saw its request cut off: the test stopped waiting for the model");
    }

    private static async Task WaitAsync(Func<bool> condition, string what, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);

        while (DateTime.UtcNow < until)
        {
            if (condition()) return;

            await Task.Delay(100);
        }

        throw new TimeoutException($"Timed out after {seconds}s waiting for: {what}.");
    }

    // ── A cut-off answer of a model that thinks ─────────────────────────────

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task ACutOffAnswerOfAModelThatThinks_IsContinuedWithoutARefusal_AndTheToolTurnThatFollowsIsNotRefused_Either(string format)
    {
        await EnableAsync(format);

        _stub.CutOffFirst = true;

        var (conversation, run) = await RunAsync();

        run["status"]!.GetValue<string>().ShouldBe("Completed", run.ToJsonString());
        _stub.Statuses.ShouldAllBe(s => s == 200, "no request was refused: the continuation carried what the provider insists on, and the saved message is one the next request can carry");
        _stub.Bodies.Count.ShouldBe(3, "the cut-off call, the continuation (which asks for a tool), the call that follows the tool");

        var continuation = _stub.Bodies[1]!;
        var messages = continuation["messages"]!.AsArray();

        messages.Last()!.ToJsonString().ShouldContain("cut off by the output length limit");

        var carried = messages[^2]!;

        carried["role"]!.GetValue<string>().ShouldBe("assistant");

        if (format == "openai-chat") carried["reasoning_content"]!.GetValue<string>().ShouldBe(ProviderBehaviourStub.ReasoningCanary, "DeepSeek refuses an assistant message that comes back without its reasoning");
        else carried.ToJsonString().ShouldNotContain(ProviderBehaviourStub.Signature, Case.Sensitive, "Anthropic takes the thinking back only in the turn in progress; an earlier assistant message goes without it");

        var saved = (await ConversationRawAsync(conversation));

        saved.ShouldContain("Half an ");
        saved.ShouldContain("All done.");
        saved.ShouldNotContain("cut off by the output length limit");
        saved.ShouldNotContain(ProviderBehaviourStub.Signature);
        saved.ShouldNotContain(ProviderBehaviourStub.ReasoningCanary);
    }
}
