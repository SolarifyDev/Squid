using System.Linq;
using Shouldly;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.E2ETests.Routing.Feeds;
using Squid.Message.Enums.Account;
using Xunit;
using static Squid.E2ETests.Assistant.AssistantTestSupport;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// High fidelity: the assistant's conversation, run and tool loop over HTTP through the real API host (JWT and API-key authentication, the Mediator pipeline, the hosted run worker, the
/// real tool executor and MCP tools) on a real isolated Postgres, speaking to a real Kestrel stub on a loopback port in both wire formats. A person asks what environments exist; the stub asks for
/// the tool; the tool runs as that person. The run's events stream over SSE; a lease expired mid-run hands it to another claim without a duplicate message; a cancel ends it Cancelled.
/// </summary>
[Trait("Category", "AssistantE2E")]
public class AssistantRunsE2ETests : IClassFixture<AssistantRunsHostFixture<AssistantRunsE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/assistant-conversations";
    private const string Settings = "/api/v2/assistant-model-settings";

    private readonly AssistantRunsHostFixture<AssistantRunsE2ETests> _fixture;

    private RoutingCaller _administrator;
    private RoutingCaller _person;
    private RoutingCaller _otherPerson;
    private RoutingCaller _agent;
    private DeliveryWorld _visible;
    private DeliveryWorld _hidden;
    private StubModelServer _stub;

    public AssistantRunsE2ETests(AssistantRunsHostFixture<AssistantRunsE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _fixture.Pacing.Delay = TimeSpan.FromMilliseconds(20);
        lock (_fixture.Pacing.Waits) _fixture.Pacing.Waits.Clear();

        _administrator = await PackageCallers.AdministratorAsync(_fixture);
        _person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        _otherPerson = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        _agent = _person with { ApiKey = await CreateAgentKeyAsync() };

        var hiddenSpace = await SpaceIsolation.CreateSpaceAsync(_fixture);

        _visible = await DeliverySeed.CreateAsync(_fixture, $"asst-visible-{Guid.NewGuid():N}");
        _hidden = await DeliverySeed.CreateAsync(_fixture, $"asst-hidden-{Guid.NewGuid():N}", hiddenSpace);
        _stub = await StubModelServer.StartAsync();
    }

    public async Task DisposeAsync() => await _stub.DisposeAsync();

    private async Task<string> CreateAgentKeyAsync()
    {
        var created = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"assistant e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    // The assistant is switched on for this stub (its port is new in every test), through the real test-then-save flow.
    private async Task EnableAsync(string format)
    {
        var endpoint = format == "anthropic" ? _stub.Root : $"{_stub.Root}/v1";
        var form = new { format, endpoint, apiKey = StubModelServer.Key, model = "stub-model" };

        _stub.Script = null;

        var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Settings}/connection-tests", form);

        tested.Data!["passed"]!.GetValue<bool>().ShouldBeTrue(tested.Raw);

        var saved = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, Settings, new { enabled = true, format, endpoint, apiKey = StubModelServer.Key, model = "stub-model", options = new { maxConcurrentRuns = 3, maxSteps = 10, maxOutputTokens = 1024 } });

        saved.Status.ShouldBe(HttpStatusCode.OK, saved.Raw);

        // What the connection test sent is not part of the scenario: request numbers start at 1 for the conversation.
        lock (_stub.Bodies) _stub.Bodies.Clear();
    }

    private async Task<string> CreateConversationAsync(RoutingCaller caller = null, int? spaceId = null)
    {
        var created = await (caller ?? _person).SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = spaceId ?? _visible.SpaceId });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["id"]!.GetValue<string>();
    }

    private async Task<string> SendAsync(string conversationId, string text, RoutingCaller caller = null)
    {
        var sent = await (caller ?? _person).SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversationId}/messages", new { text });

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Raw);

        return sent.Data!["run"]!["id"]!.GetValue<string>();
    }

    private sealed record SseEvent(long Id, string Kind, JsonNode Data);

    // Reads the stream to its end (the server ends it after run.finished), calling onEvent for each event as it arrives.
    private async Task<List<SseEvent>> ReadStreamAsync(string conversationId, string runId, long after = 0, RoutingCaller caller = null, Action<SseEvent> onEvent = null, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(60));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Base}/{conversationId}/runs/{runId}/events?after={after}");

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", (caller ?? _person).Jwt);

        using var response = await _fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

        if (response.StatusCode != HttpStatusCode.OK) response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/event-stream");

        return await ParseAsync(response, onEvent, cts.Token);
    }

    private static async Task<List<SseEvent>> ParseAsync(HttpResponseMessage response, Action<SseEvent> onEvent, CancellationToken ct)
    {
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var events = new List<SseEvent>();
        long id = 0;
        string kind = null;

        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("id: ")) id = long.Parse(line[4..]);
            else if (line.StartsWith("event: ")) kind = line[7..];
            else if (line.StartsWith("data: "))
            {
                var ev = new SseEvent(id, kind, JsonNode.Parse(line[6..]));

                events.Add(ev);
                onEvent?.Invoke(ev);
            }
        }

        return events;
    }

    private async Task<JsonNode> GetRunAsync(string conversationId, string runId) => (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversationId}/runs/{runId}")).Data!;

    private async Task<JsonNode> GetConversationAsync(string conversationId, RoutingCaller caller = null) => (await (caller ?? _person).SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversationId}")).Data!;

    private async Task WaitAsync(Func<Task<bool>> condition, string what, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);

        while (DateTime.UtcNow < until)
        {
            if (await condition()) return;

            await Task.Delay(100);
        }

        throw new TimeoutException($"Timed out after {seconds}s waiting for: {what}. Check assistant_run / assistant_event rows of the test database.");
    }

    private static bool HasToolResult(JsonNode body) => body.ToJsonString().Contains("tool_result") || body.ToJsonString().Contains("\"role\":\"tool\"");

    private static StubTurn EnvironmentsThenAnswer(int n, JsonNode body) => HasToolResult(body) ? StubTurn.Say("You have ", "these environments.") : StubTurn.Call("Let me check. ", new StubToolCall("call_1", "squid_list_environments", "{\"spaceId\":999}"));

    // ── The loop ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task APersonAsksWhatEnvironmentsExist_TheToolRunsAsThem_TheStreamShowsItAll_AndTheMessagesAreSaved(string format)
    {
        await EnableAsync(format);

        _stub.Script = EnvironmentsThenAnswer;

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "what environments exist");
        var events = await ReadStreamAsync(conversation, run);

        events.Select(e => e.Kind).Distinct().ShouldBe(["run.started", "text.delta", "tool.started", "tool.finished", "turn.completed", "run.finished"]);
        events.First().Kind.ShouldBe("run.started");
        events.Last().Kind.ShouldBe("run.finished");
        events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Completed");
        events.Select(e => e.Id).ShouldBe(events.Select(e => e.Id).OrderBy(i => i), "ids ascend");
        events.Where(e => e.Kind == "turn.completed").Count().ShouldBe(2);
        string.Concat(events.Where(e => e.Kind == "text.delta").Select(e => e.Data["payload"]!["text"]!.GetValue<string>())).ShouldBe("Let me check. You have these environments.");

        var finished = events.Single(e => e.Kind == "tool.finished").Data["payload"]!;

        finished["name"]!.GetValue<string>().ShouldBe("squid_list_environments");
        finished["isError"]!.GetValue<bool>().ShouldBeFalse();

        var toolResultSentToTheModel = _stub.Bodies[1]!.ToJsonString();

        toolResultSentToTheModel.ShouldContain(_visible.EnvironmentId.ToString());
        toolResultSentToTheModel.ShouldContain("asst-visible");
        toolResultSentToTheModel.ShouldNotContain("asst-hidden", Case.Insensitive);

        var detail = await GetConversationAsync(conversation);

        detail["messages"]!.AsArray().Select(m => m!["role"]!.GetValue<string>()).ShouldBe(["user", "assistant", "tool", "assistant"]);
        detail["messages"]![1]!["toolCalls"]![0]!["name"]!.GetValue<string>().ShouldBe("squid_list_environments");
        detail["messages"]![3]!["text"]!.GetValue<string>().ShouldBe("You have these environments.");
        detail["activeRun"].ShouldBeNull();
        detail["lastRun"]!["id"]!.GetValue<string>().ShouldBe(run.ToString());
        detail["lastRun"]!["status"]!.GetValue<string>().ShouldBe("Completed");
        detail["lastRun"]!["errorKind"].ShouldBeNull();

        var runState = await GetRunAsync(conversation, run);

        runState["status"]!.GetValue<string>().ShouldBe("Completed");
        runState["inputTokens"]!.GetValue<long>().ShouldBe(20);
        runState["outputTokens"]!.GetValue<long>().ShouldBe(10);
    }

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task TheModelIsOfferedTheAllowedToolsOnly_WithoutSpaceId_AndASystemPromptNamingTheSpace(string format)
    {
        await EnableAsync(format);

        _stub.Script = (_, _) => StubTurn.Say("ok");

        var conversation = await CreateConversationAsync();

        await ReadStreamAsync(conversation, await SendAsync(conversation, "hi"));

        var body = _stub.Bodies.Single()!;
        var tools = body["tools"]!.AsArray().Select(t => t!["name"] ?? t["function"]!["name"]).Select(n => n!.GetValue<string>()).ToList();

        tools.ShouldContain("squid_list_environments");
        tools.ShouldContain("squid_get_context");
        tools.ShouldContain("squid_apply_plan");
        tools.ShouldNotContain("squid_prepare_package_upload");
        body.ToJsonString().ShouldContain("You can change things in one way only");
        body["max_tokens"]?.GetValue<int>().ShouldBe(1024);
    }

    [Fact]
    public async Task TheStreamResumesAfterACursor_AndAFinishedRunStillStreamsItsEvents()
    {
        await EnableAsync("openai-chat");

        _stub.Script = (_, _) => StubTurn.Say("one", "two");

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "hi");
        var all = await ReadStreamAsync(conversation, run);
        var later = await ReadStreamAsync(conversation, run, after: all[1].Id);

        later.Select(e => e.Id).ShouldBe(all.Skip(2).Select(e => e.Id));
        later.Last().Kind.ShouldBe("run.finished");
    }

    [Fact]
    public async Task AFailedModelCall_EndsTheRunFailed_WithASafeKind_AndLeaksNeitherTheKeyNorTheProvidersBody()
    {
        await EnableAsync("openai-chat");

        _stub.RejectKey = true;

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "hi");
        var events = await ReadStreamAsync(conversation, run);
        var failed = events.Single(e => e.Kind == "run.failed").Data["payload"]!;
        var runState = await GetRunAsync(conversation, run);

        failed["kind"]!.GetValue<string>().ShouldBe("ModelUnauthorized");
        events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Failed");
        runState["status"]!.GetValue<string>().ShouldBe("Failed");
        runState["errorKind"]!.GetValue<string>().ShouldBe("ModelUnauthorized");
        string.Join("\n", events.Select(e => e.Data.ToJsonString())).ShouldNotContain(StubModelServer.Key);
        string.Join("\n", events.Select(e => e.Data.ToJsonString())).ShouldNotContain(StubModelServer.BodyCanary);
        runState.ToJsonString().ShouldNotContain(StubModelServer.BodyCanary);
        var detail = await GetConversationAsync(conversation);

        detail["messages"]!.AsArray().Count.ShouldBe(1, "a failed run saves no answer");
        detail["activeRun"].ShouldBeNull();
        detail["lastRun"]!["status"]!.GetValue<string>().ShouldBe("Failed");
        detail["lastRun"]!["errorKind"]!.GetValue<string>().ShouldBe("ModelUnauthorized");
    }

    // ── No time limit, a real connection ────────────────────────────────────

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task AModelThatStaysSilentForSeconds_IsNotCutOff_ByAnythingButItsOwnAnswer(string format)
    {
        await EnableAsync(format);

        _stub.Script = (_, _) => new StubTurn([], Hold: ct => Task.Delay(TimeSpan.FromSeconds(4), ct)) { };

        var conversation = await CreateConversationAsync();
        var events = await ReadStreamAsync(conversation, await SendAsync(conversation, "hi"));

        events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Completed", "no time limit is set, so only the answer ends the run");
        events.Select(e => e.Kind).ShouldNotContain("run.failed");
    }

    [Fact]
    public async Task AConnectionThatBreaksMidAnswer_EndsTheRunWithTheConnectionLostMessage_AsAnUnreachableModel()
    {
        await EnableAsync("openai-chat");

        var dropped = new DroppedOnceShown();
        _stub.Script = (_, _) => dropped.Turn("part of an answer");

        var conversation = await CreateConversationAsync();
        var events = await ReadStreamAsync(conversation, await SendAsync(conversation, "hi"), onEvent: dropped.OnEvent);
        var failed = events.Single(e => e.Kind == "run.failed").Data["payload"]!;

        failed["kind"]!.GetValue<string>().ShouldBe("ModelUnreachable");
        failed["message"]!.GetValue<string>().ShouldContain("connection to the model was lost");
        events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Failed");
    }

    [Fact]
    public async Task AnEndpointThatRedirects_FailsTheRunClearly_AndNeitherTheKeyNorTheConversationReachesTheOtherHost()
    {
        await EnableAsync("openai-chat");
        await using var mover = await StubModelServer.StartAsync();

        mover.RedirectTo = $"{_stub.Root}/v1/chat/completions";

        // The settings cannot be saved with an endpoint that redirects (the test refuses it), so the saved endpoint is moved the way an operator's gateway would be moved under it.
        await ScalarAsync(_fixture, $"UPDATE assistant_model_settings SET endpoint = '{mover.Root}/v1' WHERE id = 1 RETURNING 1");

        var conversation = await CreateConversationAsync();
        var events = await ReadStreamAsync(conversation, await SendAsync(conversation, "my secret question"));
        var failed = events.Single(e => e.Kind == "run.failed").Data["payload"]!;

        failed["kind"]!.GetValue<string>().ShouldBe("ModelUnavailable");
        failed["message"]!.GetValue<string>().ShouldContain("redirected");
        _stub.Bodies.ShouldBeEmpty("nothing was sent on to the address the redirect named");
    }

    [Fact]
    public async Task ARunWithAMaxRunTime_EndsAsLimitReached_WhenItsMinutesArePassed()
    {
        await EnableAsync("openai-chat");
        await ScalarAsync(_fixture, "UPDATE assistant_model_settings SET options = '{\"maxRunMinutes\":1}'::jsonb WHERE id = 1 RETURNING 1");

        _stub.Script = (_, _) => new StubTurn([], Hold: ct => Task.Delay(Timeout.Infinite, ct));

        var conversation = await CreateConversationAsync();
        var events = await ReadStreamAsync(conversation, await SendAsync(conversation, "hi"), timeout: TimeSpan.FromSeconds(120));
        var failed = events.Single(e => e.Kind == "run.failed").Data["payload"]!;

        failed["kind"]!.GetValue<string>().ShouldBe("LimitReached");
        failed["message"]!.GetValue<string>().ShouldContain("1 minutes for one run");
    }

    [Fact]
    public async Task TheAssistantSwitchedOffWhileARunWorks_EndsTheRun_BeforeItsNextModelCall()
    {
        await EnableAsync("openai-chat");

        var release = new TaskCompletionSource();

        _stub.Script = (n, _) => n == 1 ? new StubTurn(["looking"], [new StubToolCall("c1", "squid_get_context", "{}")], Hold: ct => release.Task.WaitAsync(ct)) : StubTurn.Say("never");

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "hi");

        await WaitAsync(() => Task.FromResult(_stub.Bodies.Count == 1), "the first model call");
        await ScalarAsync(_fixture, "UPDATE assistant_model_settings SET enabled = false WHERE id = 1 RETURNING 1");
        release.TrySetResult();

        var events = await ReadStreamAsync(conversation, run);

        events.Single(e => e.Kind == "run.failed").Data["payload"]!["kind"]!.GetValue<string>().ShouldBe("AssistantDisabled");
        _stub.Bodies.Count.ShouldBe(1, "the second model call was never made");
    }

    // ── Who may do what ─────────────────────────────────────────────────────

    [Fact]
    public async Task AnAiAgentKey_AndAPersonsOwnApiKey_CannotStartSendOrCancel_OnlyThePersonSignedIn_Can()
    {
        await EnableAsync("openai-chat");

        _stub.Script = (_, _) => StubTurn.Say("ok");

        var byAgent = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, Base, new { spaceId = _visible.SpaceId });
        var byKey = await _person.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, Base, new { spaceId = _visible.SpaceId });

        byAgent.Status.ShouldBe(HttpStatusCode.Forbidden, byAgent.Raw);
        byAgent.Body!["errorKind"]!.GetValue<string>().ShouldBe("HumanOnlyOperation");
        byKey.Status.ShouldBe(HttpStatusCode.Forbidden, byKey.Raw);
        byKey.Body!["errorKind"]!.GetValue<string>().ShouldBe("InteractiveSessionRequired");

        var conversation = await CreateConversationAsync();
        var sendByAgent = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = "hi" });
        var sendByKey = await _person.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = "hi" });
        var cancelByAgent = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"{Base}/{conversation}/runs/{Guid.NewGuid()}/cancel", new { });

        sendByAgent.Status.ShouldBe(HttpStatusCode.Forbidden, sendByAgent.Raw);
        sendByKey.Status.ShouldBe(HttpStatusCode.Forbidden, sendByKey.Raw);
        sendByKey.Body!["errorKind"]!.GetValue<string>().ShouldBe("InteractiveSessionRequired");
        cancelByAgent.Status.ShouldBe(HttpStatusCode.Forbidden, cancelByAgent.Raw);
        (await GetConversationAsync(conversation))["messages"]!.AsArray().ShouldBeEmpty();
        _stub.Bodies.ShouldBeEmpty("the model was never called");
    }

    [Fact]
    public async Task AConversationOfAnotherPerson_IsNotFound_ToRead_Send_Cancel_AndStream_AndNeverListed()
    {
        await EnableAsync("openai-chat");

        _stub.Script = (_, _) => StubTurn.Say("ok");

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "private question");

        await ReadStreamAsync(conversation, run);

        var read = await _otherPerson.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversation}");
        var getRun = await _otherPerson.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversation}/runs/{run}");
        var send = await _otherPerson.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = "hi" });
        var cancel = await _otherPerson.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{run}/cancel", new { });
        var stream = await _otherPerson.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversation}/runs/{run}/events");
        var list = await _otherPerson.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Base);
        var mine = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Base);

        new[] { read, getRun, send, cancel, stream }.Select(a => a.Status).ShouldAllBe(s => s == HttpStatusCode.NotFound);
        read.Raw.ShouldNotContain("private question");
        list.Data!["totalCount"]!.GetValue<int>().ShouldBe(0);
        mine.Data!["items"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()).ShouldContain(conversation);
    }

    [Fact]
    public async Task StartingIsRefused_WhenTheAssistantIsOff_WhenTheSpaceIsNotTheirs_AndWhenTheSpaceDisablesAiAgents()
    {
        await EnableAsync("openai-chat");

        var notMember = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = _hidden.SpaceId }, spaceId: null);

        notMember.Status.ShouldBe(HttpStatusCode.Forbidden, notMember.Raw);

        var memberOfTwo = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], _hidden.SpaceId);

        await SetAgentAccessAsync(_fixture, _administrator, _hidden.SpaceId, 3);

        var disabled = await memberOfTwo.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = _hidden.SpaceId }, spaceId: null);

        disabled.Status.ShouldBe(HttpStatusCode.Forbidden, disabled.Raw);

        var off = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, Settings, new { enabled = false, format = "openai-chat", endpoint = $"{_stub.Root}/v1", model = "stub-model" });

        off.Status.ShouldBe(HttpStatusCode.OK, off.Raw);

        var whenOff = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = _visible.SpaceId });

        whenOff.Status.ShouldBe(HttpStatusCode.Conflict, whenOff.Raw);
    }

    // ── Errors carry a stable kind, so the web client never matches message text ──

    private static void ShouldFailWith(RoutingAnswer answer, HttpStatusCode status, string errorKind)
    {
        answer.Status.ShouldBe(status, answer.Raw);
        answer.Body!["errorKind"]!.GetValue<string>().ShouldBe(errorKind, answer.Raw);
    }

    [Fact]
    public async Task EveryRefusal_AnswersItsStatus_AndItsStableErrorKind()
    {
        await EnableAsync("openai-chat");

        _stub.Script = (_, _) => new StubTurn(["partial answer"], Hold: ct => Task.Delay(Timeout.Infinite, ct));

        var both = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], _visible.SpaceId, _hidden.SpaceId);
        var conversation = await CreateConversationAsync();

        ShouldFailWith(await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { }, spaceId: null), HttpStatusCode.BadRequest, "AssistantSpaceRequired");
        ShouldFailWith(await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = _hidden.SpaceId }, spaceId: null), HttpStatusCode.Forbidden, "AssistantSpaceNotAccessible");
        ShouldFailWith(await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = "   " }), HttpStatusCode.BadRequest, "AssistantMessageInvalid");
        ShouldFailWith(await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{Guid.NewGuid()}"), HttpStatusCode.NotFound, "AssistantConversationNotFound");
        ShouldFailWith(await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversation}/runs/{Guid.NewGuid()}"), HttpStatusCode.NotFound, "AssistantRunNotFound");
        ShouldFailWith(await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{Guid.NewGuid()}/cancel", new { }), HttpStatusCode.NotFound, "AssistantRunNotFound");
        ShouldFailWith(await _otherPerson.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversation}"), HttpStatusCode.NotFound, "AssistantConversationNotFound");
        ShouldFailWith(await _person.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = "hi" }), HttpStatusCode.Forbidden, "InteractiveSessionRequired");

        var run = await SendAsync(conversation, "hi");

        ShouldFailWith(await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = "again" }), HttpStatusCode.Conflict, "AssistantRunActive");

        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{run}/cancel", new { })).Status.ShouldBe(HttpStatusCode.OK);

        await SetAgentAccessAsync(_fixture, _administrator, _hidden.SpaceId, 3);

        ShouldFailWith(await both.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = _hidden.SpaceId }, spaceId: null), HttpStatusCode.Forbidden, "AssistantSpaceDisabled");

        var off = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, Settings, new { enabled = false, format = "openai-chat", endpoint = $"{_stub.Root}/v1", model = "stub-model" });

        off.Status.ShouldBe(HttpStatusCode.OK, off.Raw);

        ShouldFailWith(await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = _visible.SpaceId }), HttpStatusCode.Conflict, "AssistantNotEnabled");
    }

    [Fact]
    public async Task TheList_IsOfOneSpace_PagesAndCountsOnlyIt_AndIsNeverAnotherPersons()
    {
        await EnableAsync("openai-chat");

        var both = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], _visible.SpaceId, _hidden.SpaceId);

        for (var i = 0; i < 3; i++) await CreateConversationAsync(both, _visible.SpaceId);

        await CreateConversationAsync(both, _hidden.SpaceId);
        await CreateConversationAsync(_person, _visible.SpaceId);

        var firstPage = await both.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?take=2", spaceId: _visible.SpaceId);
        var secondPage = await both.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?take=2&skip=2", spaceId: _visible.SpaceId);
        var other = await both.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Base, spaceId: _hidden.SpaceId);
        var byQuery = await both.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?spaceId={_hidden.SpaceId}", spaceId: null);

        firstPage.Data!["totalCount"]!.GetValue<int>().ShouldBe(3, firstPage.Raw);
        firstPage.Data["items"]!.AsArray().Count.ShouldBe(2);
        secondPage.Data!["items"]!.AsArray().Count.ShouldBe(1);
        other.Data!["totalCount"]!.GetValue<int>().ShouldBe(1, other.Raw);
        other.Data["items"]!.AsArray().Single()!["spaceId"]!.GetValue<int>().ShouldBe(_hidden.SpaceId);
        byQuery.Data!["totalCount"]!.GetValue<int>().ShouldBe(1, byQuery.Raw);
    }

    [Fact]
    public async Task TheList_WithNoSpace_OrANonPositiveOne_Is400()
    {
        var none = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Base, spaceId: null);
        var zero = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?spaceId=0", spaceId: null);

        none.Status.ShouldBe(HttpStatusCode.BadRequest, none.Raw);
        none.Body!["fieldErrors"]!.ToJsonString().ShouldContain("SpaceId", Case.Insensitive);
        zero.Status.ShouldBe(HttpStatusCode.BadRequest, zero.Raw);
    }

    // ── One run at a time, cancel, takeover ─────────────────────────────────

    [Fact]
    public async Task AMessageWhileARunIsActive_Is409_AndACancelMidStream_EndsTheRunCancelled_WithNoPartialAnswerSaved()
    {
        await EnableAsync("openai-chat");

        _stub.Script = (_, _) => new StubTurn(["partial answer"], Hold: ct => Task.Delay(Timeout.Infinite, ct));

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "hi");
        var seenText = new TaskCompletionSource();
        var streamed = ReadStreamAsync(conversation, run, onEvent: e => { if (e.Kind == "text.delta") seenText.TrySetResult(); });

        await seenText.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var second = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = "again" });

        second.Status.ShouldBe(HttpStatusCode.Conflict, second.Raw);

        var cancel = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{run}/cancel", new { });

        cancel.Status.ShouldBe(HttpStatusCode.OK, cancel.Raw);

        var events = await streamed;

        events.Last().Kind.ShouldBe("run.finished");
        events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Cancelled");
        (await GetRunAsync(conversation, run))["status"]!.GetValue<string>().ShouldBe("Cancelled");
        (await GetConversationAsync(conversation))["messages"]!.AsArray().Count.ShouldBe(1, "the user's message only: the turn that was cut off saved nothing");
        await WaitAsync(() => Task.FromResult(_stub.Aborted == 1), "the stub saw its held request cut off by the cancelled run");

        var next = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = "now it is free" });

        next.Status.ShouldBe(HttpStatusCode.OK, next.Raw);
    }

    [Fact]
    public async Task ARunWhoseWorkerDied_IsTakenOverByAnotherClaim_AndFinishesOnce_WithNoDuplicateMessage()
    {
        await EnableAsync("openai-chat");

        var release = new TaskCompletionSource();

        _stub.Script = (n, _) => n == 1 ? new StubTurn(["first attempt text"], Hold: ct => release.Task.WaitAsync(ct)) : StubTurn.Say("Recovered ", "answer");

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "hi");

        await WaitAsync(() => Task.FromResult(_stub.Bodies.Count == 1), "the first attempt's model call");

        // The pod "dies": nothing renews its lease any more. Expire it until another claim takes the run (the live worker's own heartbeat may renew it in between).
        await WaitAsync(async () =>
        {
            await ScalarAsync(_fixture, $"UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = '{run}' AND attempt = 1 RETURNING 1");

            return await ScalarAsync(_fixture, $"SELECT attempt FROM assistant_run WHERE id = '{run}'") == "2";
        }, "another claim to take the expired run over (attempt 2)");

        var events = await ReadStreamAsync(conversation, run);

        release.TrySetResult();
        await Task.Delay(1500);

        events.Select(e => e.Kind).ShouldContain("run.resumed");
        events.Count(e => e.Kind == "run.finished").ShouldBe(1);
        events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Completed");

        var detail = await GetConversationAsync(conversation);

        detail["messages"]!.AsArray().Select(m => m!["text"]!.GetValue<string>()).ShouldBe(["hi", "Recovered answer"], "one answer, from the attempt that held the run");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM assistant_message WHERE conversation_id = '{conversation}'")).ShouldBe("2");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM assistant_event WHERE run_id = '{run}' AND kind = 'run.finished'")).ShouldBe("1");
        (await ScalarAsync(_fixture, $"SELECT status || attempt FROM assistant_run WHERE id = '{run}'")).ShouldBe("Completed2");
    }

    // ── Retries ─────────────────────────────────────────────────────────────

    // A reset throws away what the other side has not read yet, and an answer nobody read is no broken answer. So a connection drops only when its text is shown, and every retry waits for its own text.
    private sealed class DroppedOnceShown
    {
        private readonly SemaphoreSlim _shown = new(0);

        public StubTurn Turn(string text) => new([text], Hold: WaitAsync) { Abort = true };

        public void OnEvent(SseEvent e)
        {
            if (e.Kind == "text.delta") _shown.Release();
        }

        private async Task WaitAsync(CancellationToken ct)
        {
            if (!await _shown.WaitAsync(TimeSpan.FromSeconds(30), ct)) throw new TimeoutException("Timed out after 30s waiting for the text of this attempt (a text.delta event) to be shown before its connection drops.");
        }
    }

    private static string TextOf(IEnumerable<SseEvent> events) => events.Aggregate(string.Empty, (shown, e) => e.Kind switch
    {
        "text.delta" => shown + e.Data["payload"]!["text"]!.GetValue<string>(),
        "run.resumed" => string.Empty,
        _ => shown
    });

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task AModelThatAnswers503Twice_AndThenAnswers_CompletesTheRun_WithOneRetryEventPerRetry(string format)
    {
        await EnableAsync(format);

        _stub.Script = (n, _) => n <= 2 ? StubTurn.Fail(503) : StubTurn.Say("Back ", "again.");

        var conversation = await CreateConversationAsync();
        var events = await ReadStreamAsync(conversation, await SendAsync(conversation, "hi"));

        _stub.Bodies.Count.ShouldBe(3);
        events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Completed");
        events.Where(e => e.Kind == "model.retrying").Select(e => e.Data["payload"]!.ToJsonString()).ShouldBe(["{\"attempt\":1,\"maxAttempts\":5,\"waitSeconds\":1,\"reason\":\"server_error\"}", "{\"attempt\":2,\"maxAttempts\":5,\"waitSeconds\":2,\"reason\":\"server_error\"}"]);
        events.Select(e => e.Kind).ShouldNotContain("run.failed");
        TextOf(events).ShouldBe("Back again.");
        (await GetConversationAsync(conversation))["messages"]!.AsArray().Select(m => m!["text"]!.GetValue<string>()).ShouldBe(["hi", "Back again."]);
    }

    [Fact]
    public async Task ARateLimitWithRetryAfter_IsRetried_AndTheEventCarriesTheWaitTheProviderAsked()
    {
        await EnableAsync("openai-chat");

        _stub.Script = (n, _) => n == 1 ? StubTurn.Fail(429, ("Retry-After", "7")) : StubTurn.Say("ok");

        var conversation = await CreateConversationAsync();
        var events = await ReadStreamAsync(conversation, await SendAsync(conversation, "hi"));
        var retry = events.Single(e => e.Kind == "model.retrying").Data["payload"]!;

        retry["reason"]!.GetValue<string>().ShouldBe("rate_limited");
        retry["waitSeconds"]!.GetValue<double>().ShouldBe(7);
        events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Completed");
    }

    [Fact]
    public async Task AConnectionThatDropsMidAnswer_IsRetried_TheTextShownBeforeIsDropped_AndTheAnswerIsSavedOnce()
    {
        await EnableAsync("openai-chat");

        var dropped = new DroppedOnceShown();
        _stub.Script = (n, _) => n == 1 ? dropped.Turn("The proj") : StubTurn.Say("The projects are alpha.");

        var conversation = await CreateConversationAsync();
        var events = await ReadStreamAsync(conversation, await SendAsync(conversation, "hi"), onEvent: dropped.OnEvent);
        var kinds = events.Select(e => e.Kind).ToList();

        kinds.ShouldBe(["run.started", "text.delta", "model.retrying", "run.resumed", "text.delta", "turn.completed", "run.finished"]);
        events[2].Data["payload"]!["reason"]!.GetValue<string>().ShouldBe("connection_lost");
        TextOf(events).ShouldBe("The projects are alpha.", "a client that only knows run.resumed shows the answer once");
        (await GetConversationAsync(conversation))["messages"]!.AsArray().Select(m => m!["text"]!.GetValue<string>()).ShouldBe(["hi", "The projects are alpha."]);
    }

    [Fact]
    public async Task ARequestTheProviderRefuses_IsNotRetried_AndEndsTheRun()
    {
        await EnableAsync("openai-chat");

        _stub.Script = (_, _) => StubTurn.Fail(400);

        var conversation = await CreateConversationAsync();
        var events = await ReadStreamAsync(conversation, await SendAsync(conversation, "hi"));

        _stub.Bodies.Count.ShouldBe(1);
        events.Select(e => e.Kind).ShouldNotContain("model.retrying");
        events.Single(e => e.Kind == "run.failed").Data["payload"]!["kind"]!.GetValue<string>().ShouldBe("ModelInvalidResponse");
    }

    [Fact]
    public async Task AnEndpointThatNeverRecovers_IsRetriedFiveTimes_ThenTheRunFailsRateLimited()
    {
        await EnableAsync("openai-chat");

        _stub.Script = (_, _) => StubTurn.Fail(429);

        var conversation = await CreateConversationAsync();
        var events = await ReadStreamAsync(conversation, await SendAsync(conversation, "hi"));

        _stub.Bodies.Count.ShouldBe(6);
        events.Count(e => e.Kind == "model.retrying").ShouldBe(5);
        events.Single(e => e.Kind == "run.failed").Data["payload"]!["kind"]!.GetValue<string>().ShouldBe("ModelRateLimited");
        lock (_fixture.Pacing.Waits) _fixture.Pacing.Waits.Select(w => w.TotalSeconds).ShouldBe([1, 2, 4, 8, 16]);
    }

    [Fact]
    public async Task Cancelling_WhileARunWaitsToRetry_EndsItCancelled_AtOnce()
    {
        await EnableAsync("openai-chat");

        _fixture.Pacing.Delay = TimeSpan.FromMinutes(10);
        _stub.Script = (_, _) => StubTurn.Fail(503);

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "hi");
        var retrying = new TaskCompletionSource();
        var streamed = ReadStreamAsync(conversation, run, onEvent: e => { if (e.Kind == "model.retrying") retrying.TrySetResult(); });

        await retrying.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var clock = System.Diagnostics.Stopwatch.StartNew();

        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{run}/cancel", new { })).Status.ShouldBe(HttpStatusCode.OK);

        var events = await streamed;

        events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Cancelled");
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15), "the cancel reached the run through its next heartbeat, not after the ten minutes of the backoff");
        _stub.Bodies.Count.ShouldBe(1);
    }

    // ── A longer answer than the output limit ───────────────────────────────

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task AnAnswerCutOffByTheOutputLimit_IsContinued_OneStreamOfText_OneSavedMessage_AndTheContinueRequestIsNeverStored(string format)
    {
        await EnableAsync(format);

        _stub.Script = (n, _) => n == 1 ? new StubTurn(["The projects are alp"]) { CutOff = true } : StubTurn.Say("ha and beta.");

        var conversation = await CreateConversationAsync();
        var events = await ReadStreamAsync(conversation, await SendAsync(conversation, "hi"));

        events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Completed");
        events.Count(e => e.Kind == "turn.completed").ShouldBe(1);
        TextOf(events).ShouldBe("The projects are alpha and beta.");
        _stub.Bodies.Count.ShouldBe(2);
        _stub.Bodies[1]!.ToJsonString().ShouldContain("cut off by the output length limit");
        _stub.Bodies[0]!.ToJsonString().ShouldNotContain("cut off by the output length limit");

        var detail = await GetConversationAsync(conversation);

        detail["messages"]!.AsArray().Select(m => m!["role"]!.GetValue<string>()).ShouldBe(["user", "assistant"]);
        detail["messages"]![1]!["text"]!.GetValue<string>().ShouldBe("The projects are alpha and beta.");
        detail.ToJsonString().ShouldNotContain("cut off by the output length limit");
    }

    [Fact]
    public async Task TwoCutOffsInARowThatAddNothing_EndTheRunAsLimitReached_WithTheTextSoFarSaved()
    {
        await EnableAsync("openai-chat");

        _stub.Script = (n, _) => new StubTurn(n == 1 ? ["Half an ans"] : []) { CutOff = true };

        var conversation = await CreateConversationAsync();
        var events = await ReadStreamAsync(conversation, await SendAsync(conversation, "hi"));

        events.Single(e => e.Kind == "run.failed").Data["payload"]!["kind"]!.GetValue<string>().ShouldBe("LimitReached");
        _stub.Bodies.Count.ShouldBe(3);
        (await GetConversationAsync(conversation))["messages"]!.AsArray().Last()!["text"]!.GetValue<string>().ShouldBe("Half an ans");
    }

    // ── Waiting for a deployment ────────────────────────────────────────────

    private async Task<int> SeedExecutingTaskAsync()
    {
        var task = new Squid.Core.Persistence.Entities.Deployments.ServerTask
        {
            Name = $"assistant wait {Guid.NewGuid():N}"[..24], Description = "assistant wait", QueueTime = DateTimeOffset.UtcNow, StartTime = DateTimeOffset.UtcNow, State = "Executing", ServerTaskType = "Deploy", ProjectId = _visible.ProjectId, EnvironmentId = _visible.EnvironmentId, SpaceId = _visible.SpaceId,
            LastModifiedDate = DateTimeOffset.UtcNow, BusinessProcessState = "Queued", StateOrder = 1, Weight = 1, BatchId = 0, JSON = string.Empty, ServerNodeId = Guid.NewGuid(), DataVersion = []
        };

        await _fixture.Run<Squid.Core.Persistence.SquidDbContext>(async db =>
        {
            db.Set<Squid.Core.Persistence.Entities.Deployments.ServerTask>().Add(task);

            await db.SaveChangesAsync();
        });

        return task.Id;
    }

    [Fact]
    public async Task AnAssistantFollowingADeployment_WithUntilDone_UsesOneToolCall_NotOnePerLogLine_AndAnswersWhenTheTaskFinishes()
    {
        await EnableAsync("openai-chat");

        var taskId = await SeedExecutingTaskAsync();

        _stub.Script = (n, _) => n == 1 ? StubTurn.Call(null, new StubToolCall("c1", "squid_wait_task", $"{{\"taskId\":{taskId},\"untilDone\":true}}")) : StubTurn.Say("It finished.");

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "follow the deployment");
        var started = new TaskCompletionSource();
        var streamed = ReadStreamAsync(conversation, run, onEvent: e => { if (e.Kind == "tool.started") started.TrySetResult(); });

        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        for (var i = 1; i <= 3; i++)
        {
            await ScalarAsync(_fixture, $"INSERT INTO server_task_log (id, server_task_id, sequence_number, category, message_text, occurred_at, source) VALUES (nextval('server_task_log_id_seq'), {taskId}, {i}, 0, 'progress line {i}', now(), 'e2e') RETURNING 1");
            await Task.Delay(1500);
        }

        _stub.Bodies.Count.ShouldBe(1, "new log lines did not bring the model back: it waits for the end");

        await ScalarAsync(_fixture, $"UPDATE server_task SET state = 'Success', completed_time = now() WHERE id = {taskId} RETURNING 1");

        var events = await streamed;

        events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Completed");
        _stub.Bodies.Count.ShouldBe(2);
        _stub.Bodies[1]!.ToJsonString().ShouldContain("Success");
        _stub.Bodies[1]!.ToJsonString().ShouldContain("progress line 3");
    }

    [Fact]
    public async Task Cancelling_TheRun_WhileItWaitsForADeployment_EndsTheWaitAtOnce()
    {
        await EnableAsync("openai-chat");

        var taskId = await SeedExecutingTaskAsync();

        _stub.Script = (n, _) => n == 1 ? StubTurn.Call(null, new StubToolCall("c1", "squid_wait_task", $"{{\"taskId\":{taskId},\"untilDone\":true}}")) : StubTurn.Say("never");

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "follow the deployment");
        var started = new TaskCompletionSource();
        var streamed = ReadStreamAsync(conversation, run, onEvent: e => { if (e.Kind == "tool.started") started.TrySetResult(); });

        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(1500);

        var clock = System.Diagnostics.Stopwatch.StartNew();

        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{run}/cancel", new { })).Status.ShouldBe(HttpStatusCode.OK);

        var events = await streamed;

        events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Cancelled");
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
        _stub.Bodies.Count.ShouldBe(1);
    }

    // ── A faster start ──────────────────────────────────────────────────────

    [Fact]
    public async Task ANewRun_StartsAtOnce_EvenAfterTheWorkerHasBeenIdleLongEnoughToPollSlowly()
    {
        await EnableAsync("openai-chat");

        _stub.Script = (_, _) => StubTurn.Say("ok");

        var conversation = await CreateConversationAsync();

        // A worker that has just run something has read that the assistant is on.
        await ReadStreamAsync(conversation, await SendAsync(conversation, "hello"));

        _fixture.Wake.Stretch();

        try
        {
            await WaitAsync(() => Task.FromResult(_fixture.Wake.SleepsLong), "the idle worker to begin a wait of half an hour");

            // No time is compared: a run that only the worker's own next look would find does not start before the stream's minute is over.
            var events = await ReadStreamAsync(conversation, await SendAsync(conversation, "hello again"));

            events.Last().Data["payload"]!["status"]!.GetValue<string>().ShouldBe("Completed", "the sent message woke the worker");
        }
        finally
        {
            _fixture.Wake.Restore();
        }
    }
}
