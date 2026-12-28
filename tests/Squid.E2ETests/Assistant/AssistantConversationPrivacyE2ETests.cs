using System.Linq;
using Shouldly;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Squid.Api.Mcp;
using Squid.Api.OpenApi;
using Squid.E2ETests.OpenApi;
using Squid.Message.Attributes;
using Squid.Message.Commands.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Spaces;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.E2ETests.Routing.Feeds;
using Squid.Message.Enums.Account;
using Xunit;
using static Squid.E2ETests.Assistant.AssistantTestSupport;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// High fidelity: what a person tells the assistant stays theirs, over HTTP through the real API host (Mediator pipeline with its real logger, JWT and API-key authentication, the hosted run worker) on a real
/// isolated Postgres, against a real Kestrel stub model. The log a call leaves (captured from the production Serilog logger) never carries the conversation; an AI agent, the assistant itself included, is refused
/// every conversation message; an owner who lost their space finds the conversation gone (and an open stream ends); a conversation is deleted with everything that hangs on it, and so is every conversation of a deleted space.
/// </summary>
[Trait("Category", "AssistantE2E")]
public class AssistantConversationPrivacyE2ETests : IClassFixture<ApiHostE2EFixture<AssistantConversationPrivacyE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/assistant-conversations";
    private const string Settings = "/api/v2/assistant-model-settings";

    private readonly ApiHostE2EFixture<AssistantConversationPrivacyE2ETests> _fixture;
    private readonly CapturingLogSink _logs = new();

    private RoutingCaller _administrator;
    private RoutingCaller _person;
    private RoutingCaller _otherPerson;
    private RoutingCaller _agent;
    private DeliveryWorld _visible;
    private StubModelServer _stub;

    public AssistantConversationPrivacyE2ETests(ApiHostE2EFixture<AssistantConversationPrivacyE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        MultiplexCapturingSink.Instance.Register(_logs);

        _administrator = await PackageCallers.AdministratorAsync(_fixture);
        _person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        _otherPerson = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        _agent = _person with { ApiKey = await CreateAgentKeyAsync() };
        _visible = await DeliverySeed.CreateAsync(_fixture, $"priv-visible-{Guid.NewGuid():N}");
        _stub = await StubModelServer.StartAsync();
    }

    public async Task DisposeAsync()
    {
        MultiplexCapturingSink.Instance.Unregister(_logs);

        await _stub.DisposeAsync();
    }

    private async Task<string> CreateAgentKeyAsync()
    {
        var created = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"assistant privacy e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    private async Task EnableAsync()
    {
        var form = new { format = "openai-chat", endpoint = $"{_stub.Root}/v1", apiKey = StubModelServer.Key, model = "stub-model" };

        _stub.Script = null;

        var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Settings}/connection-tests", form);

        tested.Data!["passed"]!.GetValue<bool>().ShouldBeTrue(tested.Raw);

        var saved = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, Settings, new { enabled = true, form.format, form.endpoint, apiKey = StubModelServer.Key, model = "stub-model", limits = new { maxConcurrentConversations = 3, maxTurnsPerRun = 10, maxOutputTokensPerTurn = 1024, maxRunDurationSeconds = 60 } });

        saved.Status.ShouldBe(HttpStatusCode.OK, saved.Raw);

        lock (_stub.Bodies) _stub.Bodies.Clear();
    }

    private async Task<string> CreateConversationAsync(RoutingCaller caller = null, int? spaceId = null, string title = null)
    {
        var created = await (caller ?? _person).SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = spaceId ?? _visible.SpaceId, title }, spaceId: spaceId ?? _visible.SpaceId);

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["id"]!.GetValue<string>();
    }

    private async Task<string> SendAsync(string conversationId, string text, RoutingCaller caller = null)
    {
        var sent = await (caller ?? _person).SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversationId}/messages", new { text });

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Raw);

        return sent.Data!["run"]!["id"]!.GetValue<string>();
    }

    private Task<RoutingAnswer> GetAsync(string path, RoutingCaller caller = null, Credential credential = Credential.Jwt) => (caller ?? _person).SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{path}");

    // Reads an event stream to its end, or until the timeout; the server ends it after run.finished.
    private async Task<(HttpStatusCode Status, int Events)> StreamAsync(string conversationId, string runId, RoutingCaller caller = null, int seconds = 60, Action onEvent = null)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Base}/{conversationId}/runs/{runId}/events");

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", (caller ?? _person).Jwt);

        using var response = await _fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

        if (response.StatusCode != HttpStatusCode.OK) return (response.StatusCode, 0);

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        var events = 0;

        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (!line.StartsWith("data: ")) continue;

            events++;
            onEvent?.Invoke();
        }

        return (response.StatusCode, events);
    }

    private static string Canary(string what) => $"{what}-{Guid.NewGuid():N}";

    // ── The log ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task WhatIsSaidAndAnswered_IsNeverLogged_YetTheCallerStillGetsAllOfIt()
    {
        await EnableAsync();

        var (title, question, answer) = (Canary("title-canary"), Canary("question-canary"), Canary("answer-canary"));

        _stub.Script = (_, body) => body.ToJsonString().Contains("tool_result") || body.ToJsonString().Contains("\"role\":\"tool\"") ? StubTurn.Say(answer) : StubTurn.Call("checking", new StubToolCall("call_1", "squid_list_environments", "{\"spaceId\":999}"));

        var conversation = await CreateConversationAsync(title: title);
        var run = await SendAsync(conversation, question);

        (await StreamAsync(conversation, run)).Events.ShouldBeGreaterThan(0);

        var read = await GetAsync(conversation);

        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        read.Raw.ShouldContain(title);
        read.Raw.ShouldContain(question);
        read.Raw.ShouldContain(answer);
        read.Data!["messages"]!.AsArray().Count.ShouldBe(4);

        var listed = await GetAsync($"?spaceId={_visible.SpaceId}");

        listed.Raw.ShouldContain(title);

        foreach (var canary in new[] { title, question, answer }) _logs.Messages.Where(m => m.Contains(canary, StringComparison.Ordinal)).ShouldBeEmpty($"a captured log line carries {canary}");

        // This conversation's reads only: the capturing sink hears every host of the run, and other classes read their own conversations at the same time.
        var handled = _logs.Messages.Where(m => m.Contains("Message \"GetAssistantConversationRequest\" handled", StringComparison.Ordinal) && m.Contains(conversation, StringComparison.Ordinal)).ToList();

        handled.ShouldNotBeEmpty("the pipeline logged the read of the conversation");
        handled.ShouldAllBe(m => m.Contains("[not logged, 4 items]") && m.Contains("Completed"), "the log shows how many messages, and how the run ended");
        _logs.Messages.ShouldContain(m => m.Contains("Handling message \"SendAssistantMessageCommand\"") && m.Contains($"[not logged, {question.Length} characters]"));
        _logs.Messages.ShouldContain(m => m.Contains("Handling message \"CreateAssistantConversationCommand\"") && m.Contains($"[not logged, {title.Length} characters]"));
    }

    [Fact]
    public async Task AnOversizedMessage_IsRefused_WithoutItsTextEverReachingTheLog()
    {
        await EnableAsync();

        var conversation = await CreateConversationAsync();
        var oversized = Canary("oversized-canary") + new string('x', 25_000);
        var refused = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = oversized });

        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("AssistantMessageInvalid");
        _logs.Messages.Where(m => m.Contains("oversized-canary", StringComparison.Ordinal)).ShouldBeEmpty();
        _logs.Messages.ShouldContain(m => m.Contains("[not logged, 25") && m.Contains("characters]"));
    }

    // The attribute is for the server's log only: the schemas the API documents are the declared types, property for property, with their types.
    [Fact]
    public async Task TheNotLoggedAttribute_ChangesNothingInTheOpenApiDocument()
    {
        var json = await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Canonical);
        var document = OpenApiHttp.Parse(json).Document;

        json.ShouldNotContain("notLogged", Case.Insensitive);
        json.ShouldNotContain("not logged", Case.Insensitive);

        foreach (var type in new[] { typeof(AssistantConversationDto), typeof(AssistantMessageDto), typeof(AssistantToolCallDto), typeof(AssistantConversationDetailDto), typeof(SendAssistantMessageCommand), typeof(CreateAssistantConversationCommand) })
        {
            var schema = document.Components.Schemas[type.Name];
            var declared = type.GetProperties().Select(p => char.ToLowerInvariant(p.Name[0]) + p.Name[1..]).Order(StringComparer.Ordinal).ToList();

            schema.Properties.Keys.Order(StringComparer.Ordinal).ShouldBe(declared);

            foreach (var property in type.GetProperties().Where(p => p.IsDefined(typeof(NotLoggedAttribute), true)))
            {
                var documented = schema.Properties[char.ToLowerInvariant(property.Name[0]) + property.Name[1..]];

                documented.Type.ShouldBe(property.PropertyType == typeof(string) ? "string" : "array", $"{type.Name}.{property.Name} is documented as the type it is");
            }
        }
    }

    // ── Who may read a conversation ─────────────────────────────────────────

    [Fact]
    public async Task AnAiAgentKey_CannotReadListOrReadARunOfAConversation_ButAPersonsOwnApiKeyStillCan()
    {
        await EnableAsync();

        _stub.Script = (_, _) => StubTurn.Say("ok");

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "a private question");

        await StreamAsync(conversation, run);

        foreach (var path in new[] { conversation, $"?spaceId={_visible.SpaceId}", $"{conversation}/runs/{run}" })
        {
            var byAgent = await GetAsync(path, _agent, Credential.ApiKey);

            byAgent.Status.ShouldBe(HttpStatusCode.Forbidden, $"{path}: {byAgent.Raw}");
            byAgent.Body!["errorKind"]!.GetValue<string>().ShouldBe("HumanOnlyOperation");
            byAgent.Raw.ShouldNotContain("a private question");
        }

        var byOwnKey = await GetAsync(conversation, _person, Credential.ApiKey);

        byOwnKey.Status.ShouldBe(HttpStatusCode.OK, "what works for a person's own key today keeps working: " + byOwnKey.Raw);
        byOwnKey.Raw.ShouldContain("a private question");
    }

    [Fact]
    public async Task TheAssistantItself_CannotFindOrReadItsOwnConversations_ThroughTheReadTools()
    {
        await EnableAsync();

        _stub.Script = (_, _) => StubTurn.Say("ok");

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "a private question");

        await StreamAsync(conversation, run);

        var userId = UserIdOf(_person);
        var found = await ExecutorOf(_fixture).ExecuteAsync(Call(userId, _visible.SpaceId, McpTools.SearchOperations, new { query = "assistant conversation", kind = "read" }), CancellationToken.None);
        var read = await ExecutorOf(_fixture).ExecuteAsync(Call(userId, _visible.SpaceId, McpTools.CallRead, new { operationId = "AssistantConversation_GetAssistantConversation", routeValues = new { conversationId = conversation } }), CancellationToken.None);

        found.Text.ShouldContain("AssistantConversation_GetAssistantAvailability", Case.Sensitive, "the search itself works, and the availability read (no transcript) is still offered");

        foreach (var hidden in new[] { "GetAssistantConversation\"", "ListAssistantConversations", "GetAssistantRun" }) found.Text.ShouldNotContain(hidden, Case.Sensitive, "the operations that read a transcript are not offered to an agent");

        read.IsError.ShouldBeTrue(read.Text);
        read.Text.ShouldNotContain("a private question");
    }

    // ── The space of a conversation ─────────────────────────────────────────

    // A person who is a member of a space of their own and starts a conversation there; the conversation stays when the membership goes.
    private async Task<(RoutingCaller Owner, int SpaceId, string Conversation, string Run)> ConversationInOwnSpaceAsync(Func<Task> whileRunning = null)
    {
        var spaceId = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], spaceId);
        var conversation = await CreateConversationAsync(owner, spaceId);
        var run = await SendAsync(conversation, "a question from a member", owner);

        await StreamAsync(conversation, run, owner);

        return (owner, spaceId, conversation, run);
    }

    private Task LoseTheSpaceAsync(RoutingCaller owner) => ScalarAsync(_fixture, $"DELETE FROM team_member WHERE user_id = {UserIdOf(owner)} RETURNING 1");

    [Fact]
    public async Task AnOwnerWhoLostTheirSpace_FindsTheConversationNotFound_ToRead_Send_Cancel_AndStream_ButMayStillDeleteIt()
    {
        await EnableAsync();

        _stub.Script = (_, _) => StubTurn.Say("ok");

        var (owner, _, conversation, run) = await ConversationInOwnSpaceAsync();

        (await GetAsync(conversation, owner)).Status.ShouldBe(HttpStatusCode.OK);

        await LoseTheSpaceAsync(owner);

        var read = await GetAsync(conversation, owner);
        var readRun = await GetAsync($"{conversation}/runs/{run}", owner);
        var send = await owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = "hi" });
        var cancel = await owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{run}/cancel", new { });

        new[] { read, readRun, send, cancel }.Select(a => a.Status).ShouldAllBe(s => s == HttpStatusCode.NotFound, string.Join(" | ", new[] { read.Raw, readRun.Raw, send.Raw, cancel.Raw }));
        read.Raw.ShouldNotContain("a question from a member");
        (await StreamAsync(conversation, run, owner)).Status.ShouldBe(HttpStatusCode.NotFound);

        var deleted = await owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Base}/{conversation}");

        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM assistant_conversation WHERE id = '{conversation}'")).ShouldBe("0");
    }

    [Fact]
    public async Task AStreamAlreadyOpen_EndsWithinAboutHalfAMinute_OfTheOwnerLosingTheSpace()
    {
        await EnableAsync();

        var release = new TaskCompletionSource();

        _stub.Script = (_, _) => new StubTurn(["still working"], Hold: ct => release.Task.WaitAsync(ct));

        var spaceId = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], spaceId);
        var conversation = await CreateConversationAsync(owner, spaceId);
        var run = await SendAsync(conversation, "a long question", owner);
        var delivers = new TaskCompletionSource();
        var open = StreamAsync(conversation, run, owner, seconds: 120, onEvent: () => delivers.TrySetResult());

        // An event was delivered, so the stream is open: one that never opened would end at once and prove nothing.
        await delivers.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await LoseTheSpaceAsync(owner);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var ended = await Task.WhenAny(open, Task.Delay(TimeSpan.FromSeconds(60)));

        release.TrySetResult();

        ended.ShouldBe(open, "the open stream ended by itself once its owner lost the space (rechecked about every 30 seconds)");
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(45));
    }

    // ── Deleting ────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheOwnerDeletesAConversation_WithItsMessagesRunsEventsAndPendingApproval_AndItIsGone()
    {
        await EnableAsync();

        _stub.Script = (_, _) => StubTurn.Say("ok");

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "delete me");
        var other = await CreateConversationAsync();

        await StreamAsync(conversation, run);

        var plan = $"e2e-del-{Guid.NewGuid():N}";

        await ScalarAsync(_fixture, $"INSERT INTO plan_approval (plan_id, user_id, api_key_id, space_id, request_hash, state_fingerprint, confirmation_json, status, expires_at, run_id, requester_origin) VALUES ('{plan}', {UserIdOf(_person)}, 0, 1, repeat('a', 64), 'fp', '{{\"planId\":\"x\",\"risk\":3,\"expiresAt\":\"2030-01-01T00:00:00Z\",\"operations\":[]}}'::jsonb, 1, now() + interval '10 minutes', '{run}', 3) RETURNING 1");

        var byOther = await _otherPerson.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Base}/{conversation}");
        var byAgent = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Delete, $"{Base}/{conversation}");

        byOther.Status.ShouldBe(HttpStatusCode.NotFound, byOther.Raw);
        byAgent.Status.ShouldBe(HttpStatusCode.Forbidden, byAgent.Raw);
        byAgent.Body!["errorKind"]!.GetValue<string>().ShouldBe("HumanOnlyOperation");

        var deleted = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Base}/{conversation}");

        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        deleted.Code.ShouldBe(200);
        (await GetAsync(conversation)).Status.ShouldBe(HttpStatusCode.NotFound);
        (await GetAsync($"{conversation}/runs/{run}")).Status.ShouldBe(HttpStatusCode.NotFound);

        foreach (var table in new[] { $"assistant_message WHERE conversation_id = '{conversation}'", $"assistant_run WHERE conversation_id = '{conversation}'", $"assistant_event WHERE run_id = '{run}'", $"plan_approval WHERE plan_id = '{plan}'" })
            (await ScalarAsync(_fixture, $"SELECT count(*) FROM {table}")).ShouldBe("0", table);

        (await GetAsync(other)).Status.ShouldBe(HttpStatusCode.OK, "another conversation of the same person is untouched");
        (await DeleteAsync(conversation)).Status.ShouldBe(HttpStatusCode.NotFound, "a second delete finds nothing");
    }

    private Task<RoutingAnswer> DeleteAsync(string conversation) => _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Base}/{conversation}");

    [Fact]
    public async Task ADeleteWhileARunIsActive_Is409AssistantRunActive_AndKeepsTheConversation_UntilTheRunIsCancelled()
    {
        await EnableAsync();

        var release = new TaskCompletionSource();

        _stub.Script = (_, _) => new StubTurn(["working"], Hold: ct => release.Task.WaitAsync(ct));

        var conversation = await CreateConversationAsync();
        var run = await SendAsync(conversation, "a long question");

        await Task.Delay(1000);

        var refused = await DeleteAsync(conversation);

        refused.Status.ShouldBe(HttpStatusCode.Conflict, refused.Raw);
        refused.Code.ShouldBe(409);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("AssistantRunActive");
        (await GetAsync(conversation)).Status.ShouldBe(HttpStatusCode.OK, "nothing was removed");

        var cancelled = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{run}/cancel", new { });

        cancelled.Status.ShouldBe(HttpStatusCode.OK, cancelled.Raw);

        await StreamAsync(conversation, run);

        release.TrySetResult();

        (await DeleteAsync(conversation)).Status.ShouldBe(HttpStatusCode.OK);
        (await GetAsync(conversation)).Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeletingASpace_DeletesEveryConversationOfIt_AndOnlyOfIt()
    {
        await EnableAsync();

        _stub.Script = (_, _) => StubTurn.Say("ok");

        var (_, spaceId, doomed, doomedRun) = await ConversationInOwnSpaceAsync();
        var kept = await CreateConversationAsync();

        await _fixture.Run<ISpaceService>(spaces => spaces.DeleteAsync(spaceId));

        (await ScalarAsync(_fixture, $"SELECT count(*) FROM assistant_conversation WHERE id = '{doomed}'")).ShouldBe("0");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM assistant_message WHERE conversation_id = '{doomed}'")).ShouldBe("0");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM assistant_run WHERE id = '{doomedRun}'")).ShouldBe("0");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM assistant_event WHERE run_id = '{doomedRun}'")).ShouldBe("0");
        (await GetAsync(kept)).Status.ShouldBe(HttpStatusCode.OK, "a conversation of another space is untouched");
    }
}
