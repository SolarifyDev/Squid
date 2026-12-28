using System.Linq;
using Shouldly;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Squid.Api.Assistant;
using Squid.Api.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.E2ETests.Routing.Feeds;
using Xunit;
using static Squid.E2ETests.Assistant.AssistantTestSupport;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// High fidelity: a conversation answered on a person's own computer, end to end through the real API host (real Kestrel, hosted run worker, real tool executor, MCP SDK and approval endpoints) on a real isolated Postgres, with NO built-in model configured. The
/// computer is a small runner in C# that speaks the contract and calls <c>/mcp</c> with the official MCP client and its run token, as a harness's stdio proxy does. A question and its answer; a deployment that waits for the person (approved, rejected, expired, cancelled:
/// the server applies the plan, once, and hands the run back with the outcome); a computer that stops and comes back, is removed in the middle, or is never online; and a harness that tries to confirm its own plan, which deploys nothing. The bodies are kept as examples.
/// </summary>
[Trait("Category", "AssistantE2E")]
public class AssistantLocalRunsE2ETests : IClassFixture<KestrelApiHostE2EFixture<AssistantLocalRunsE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/assistant-conversations";
    private const string Runners = "/api/v2/assistant-runners";

    private readonly KestrelApiHostE2EFixture<AssistantLocalRunsE2ETests> _fixture;
    private readonly ExampleRecorder _examples = new(Environment.GetEnvironmentVariable(RunnerExamples.DirectoryVariable));

    private RoutingCaller _administrator;
    private RoutingCaller _person;
    private RoutingCaller _other;
    private int _personId;
    private DeliveryWorld _world;
    private int _releaseId;

    public AssistantLocalRunsE2ETests(KestrelApiHostE2EFixture<AssistantLocalRunsE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _administrator = await PackageCallers.AdministratorAsync(_fixture);
        _person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _other = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _personId = UserIdOf(_person);
        (_world, _releaseId) = await ReleaseWorldAsync(_fixture);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── Helpers ─────────────────────────────────────────────────────────────

    private FakeRunner NewRunner() => new(_fixture.Client, _fixture.BaseAddress, _examples);

    private async Task<FakeRunner> PairedAsync(RoutingCaller caller = null, string name = "Mars's MacBook")
    {
        caller ??= _person;

        var made = await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Runners}/pairings", new { });
        var runner = NewRunner();

        (await runner.PairAsync(made.Data!["code"]!.GetValue<string>(), name, example: null)).Status.ShouldBe(HttpStatusCode.OK);
        (await runner.PresenceAsync(example: null)).Status.ShouldBe(HttpStatusCode.OK);

        return runner;
    }

    private async Task<(string Conversation, string Run)> AskAsync(FakeRunner runner, string text = "What environments exist?", RoutingCaller caller = null)
    {
        caller ??= _person;

        var created = await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = 1, engine = new { kind = "local", runnerId = runner.Id, harness = "antigravity" } });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        var conversation = created.Data!["id"]!.GetValue<string>();
        var sent = await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text });

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Raw);

        return (conversation, sent.Data!["run"]!["id"]!.GetValue<string>());
    }

    private Task<RoutingAnswer> SendMessageAsync(string conversation, string text) => _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text });

    private async Task<string> StatusOfAsync(string conversation, string run) => (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversation}/runs/{run}")).Data!["status"]!.GetValue<string>();

    private async Task<JsonNode> RunOfAsync(string conversation, string run) => (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversation}/runs/{run}")).Data!;

    private async Task WaitForStatusAsync(string conversation, string run, string status, int seconds = 45)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        var last = string.Empty;

        while (DateTime.UtcNow < until)
        {
            last = await StatusOfAsync(conversation, run);

            if (last == status) return;

            await Task.Delay(100);
        }

        throw new TimeoutException($"Run {run} did not reach {status} within {seconds}s (last status {last}). Check assistant_run / assistant_event / plan_approval rows of the test database.");
    }

    private sealed record SseEvent(string Kind, JsonNode Payload);

    private async Task<List<SseEvent>> ReadStreamAsync(string conversation, string run)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Base}/{conversation}/runs/{run}/events?after=0");

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _person.Jwt);

        using var response = await _fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        var events = new List<SseEvent>();
        string kind = null;

        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.StartsWith("event: ")) kind = line[7..];
            else if (line.StartsWith("data: ")) events.Add(new SseEvent(kind, JsonNode.Parse(line[6..])!["payload"]));
        }

        return events;
    }

    private static string Text(IEnumerable<SseEvent> events) => string.Concat(events.Where(e => e.Kind == "text.delta").Select(e => e.Payload!["text"]!.GetValue<string>()));

    private async Task<List<JsonNode>> MessagesAsync(string conversation) => (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversation}")).Data!["messages"]!.AsArray().Select(m => m!).ToList();

    private async Task<string> PendingPlanOfAsync(string run) => (await ScalarAsync(_fixture, $"SELECT plan_id FROM plan_approval WHERE run_id = '{run}'"))!;

    private Task<string> DeploymentsAsync() => ScalarAsync(_fixture, $"SELECT count(*) FROM deployment WHERE release_id = {_releaseId} AND environment_id = {_world.EnvironmentId}");

    private Task SqlAsync(string sql) => _fixture.Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync(sql));

    private async Task DecideAsync(string plan, string decision) => (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/plans/{plan}/{decision}", new { })).Status.ShouldBe(HttpStatusCode.OK);

    private static string TextOf(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private static string ApplyWithOf(string previewText) => previewText[(previewText.LastIndexOf("applyWith: ", StringComparison.Ordinal) + "applyWith: ".Length)..].Trim();

    private static Dictionary<string, object> Args(object arguments) => JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(arguments))!;

    private object DeployArguments() => new { releaseId = _releaseId, environmentId = _world.EnvironmentId, formValues = new { Region = "eu-west" }, comments = "hotfix" };

    // What a harness does for a deployment: preview it, then apply what the preview says to apply with. Returns the apply's answer.
    private async Task<CallToolResult> PreviewAndApplyAsync(McpClient mcp, Func<string, object> applyArguments = null)
    {
        var preview = await mcp.CallToolAsync(McpTools.PlanDeploy, Args(DeployArguments()));

        preview.IsError.GetValueOrDefault().ShouldBeFalse(TextOf(preview));

        var applyWith = ApplyWithOf(TextOf(preview));

        return await mcp.CallToolAsync(McpTools.ApplyPlan, applyArguments == null ? JsonSerializer.Deserialize<Dictionary<string, object>>(applyWith) : Args(applyArguments(applyWith)));
    }

    // ── A question and its answer ───────────────────────────────────────────

    [Fact]
    public async Task AQuestion_IsAnswered_ThroughTheRunnerAndMcp_WithNoBuiltInModel_AndAReloadedConversationLooksLikeABuiltInOne()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner);
        var run = await runner.NextRunAsync(example: "work-run");

        run["id"]!.GetValue<string>().ShouldBe(runId);
        run["attempt"]!.GetValue<int>().ShouldBe(1);
        run["conversationId"]!.GetValue<string>().ShouldBe(conversation);
        run["harness"]!.GetValue<string>().ShouldBe("antigravity");
        run["space"]!["id"]!.GetValue<int>().ShouldBe(1);
        run["space"]!["name"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        run["mcpUrl"]!.GetValue<string>().ShouldBe($"{_fixture.BaseAddress.ToString().TrimEnd('/')}/mcp", "built from the address the runner itself called");
        run["leaseSeconds"]!.GetValue<int>().ShouldBe(30);
        run["runToken"]!.GetValue<string>().ShouldStartWith("sqt_");
        run["systemPrompt"]!.GetValue<string>().ShouldContain(run["space"]!["name"]!.GetValue<string>());
        run["input"]!["kind"]!.GetValue<string>().ShouldBe("message");
        run["input"]!["text"]!.GetValue<string>().ShouldBe("What environments exist?");
        run["history"]!.AsArray().Count.ShouldBe(0);
        (await StatusOfAsync(conversation, runId)).ShouldBe("Running");

        var runToken = run["runToken"]!.GetValue<string>();

        // The harness's view of Squid: only what the allowlist allows, as the person, in the run's space.
        await using var mcp = await runner.ConnectMcpAsync(runToken, run["mcpUrl"]!.GetValue<string>());

        (await mcp.ListToolsAsync()).Select(t => t.Name).Order().ShouldBe(AssistantToolAllowlist.Names(McpTools.All).Order());

        var context = await mcp.CallToolAsync(McpTools.GetContext, Args(new { spaceId = 999 }));

        context.IsError.GetValueOrDefault().ShouldBeFalse(TextOf(context));

        var data = JsonNode.Parse(context.StructuredContent!.Value.GetRawText())!["data"]!;

        data["caller"]!["origin"]!.GetValue<string>().ShouldBe("Assistant", "the server decides the origin: the harness cannot be anything else");
        data["defaultSpaceId"]!.GetValue<int>().ShouldBe(1, "the space is the run's, whatever spaceId the harness wrote");

        (await runner.McpRawAsync(runToken, "tools/call", new { name = McpTools.GetContext, arguments = new { } }, example: "mcp-tools-call")).Status.ShouldBe(HttpStatusCode.OK);
        (await runner.TextAsync(Guid.Parse(runId), 1, 1, "There are ", example: "text-ok")).Data!["status"]!.GetValue<string>().ShouldBe("Running");
        (await runner.TextAsync(Guid.Parse(runId), 1, 1, "There are ")).Data!["status"]!.GetValue<string>().ShouldBe("Running", "a repeated seq is accepted and ignored");
        (await runner.TextAsync(Guid.Parse(runId), 1, 2, "some environments.")).Status.ShouldBe(HttpStatusCode.OK);
        (await runner.HeartbeatAsync(Guid.Parse(runId), 1, example: "heartbeat-running")).Data!["status"]!.GetValue<string>().ShouldBe("Running");

        var finished = await runner.FinishAsync(Guid.Parse(runId), 1, example: "finish-completed");

        finished.Data!["status"]!.GetValue<string>().ShouldBe("Completed");
        (await runner.FinishAsync(Guid.Parse(runId), 1)).Data!["status"]!.GetValue<string>().ShouldBe("Completed", "finish is idempotent per attempt");
        (await StatusOfAsync(conversation, runId)).ShouldBe("Completed");

        var events = await ReadStreamAsync(conversation, runId);

        events.Select(e => e.Kind).Where(k => k != "text.delta").ShouldBe(["run.started", "tool.started", "tool.finished", "tool.started", "tool.finished", "turn.completed", "run.finished"]);
        Text(events).ShouldBe("There are some environments.", "the repeated piece was not shown twice");
        events.Last().Payload!["status"]!.GetValue<string>().ShouldBe("Completed");
        events.Last().Payload!["inputTokens"]!.GetValue<int>().ShouldBe(120);
        events.Last().Payload!["outputTokens"]!.GetValue<int>().ShouldBe(45);

        var messages = await MessagesAsync(conversation);

        messages.Select(m => m["role"]!.GetValue<string>()).ShouldBe(["user", "assistant", "tool", "tool", "assistant"], "the calls came before the text, so they are stored before it");
        messages[4]["text"]!.GetValue<string>().ShouldBe("There are some environments.");
        messages[1]["toolCalls"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()).ShouldBe([McpTools.GetContext, McpTools.GetContext]);
        messages[2]["toolCallId"]!.GetValue<string>().ShouldBe(messages[1]["toolCalls"]![0]!["id"]!.GetValue<string>());
        messages[3]["toolCallId"]!.GetValue<string>().ShouldBe(messages[1]["toolCalls"]![1]!["id"]!.GetValue<string>());

        (await ScalarAsync(_fixture, $"SELECT harness_version || '/' || model FROM assistant_run WHERE id = '{runId}'")).ShouldBe("1.5.31/gemini-4-neon-high");
    }

    [Fact]
    public async Task ASecondQuestion_CarriesTheConversationSoFar_AsHistory()
    {
        var runner = await PairedAsync();
        var (conversation, first) = await AskAsync(runner, "first question");
        var run = await runner.NextRunAsync();

        await runner.TextAsync(Guid.Parse(first), 1, 1, "first answer");
        await runner.FinishAsync(Guid.Parse(first), 1);
        await WaitForStatusAsync(conversation, first, "Completed");

        var sent = await SendMessageAsync(conversation, "second question");

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Raw);

        var second = await runner.NextRunAsync();

        second["input"]!["text"]!.GetValue<string>().ShouldBe("second question");
        second["history"]!.AsArray().Select(h => (h!["role"]!.GetValue<string>(), h["text"]!.GetValue<string>())).ShouldBe([("user", "first question"), ("assistant", "first answer")]);
        _ = run;
    }

    // ── A long tool call ────────────────────────────────────────────────────

    // An older runner hands the harness the first message of an answer as the answer: it must get nothing before it, though its harness asked for progress all the same.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWaitForADeployment_TellsHowItGoes_OnlyThroughARunnerThatPassesItOn(bool relaysProgress)
    {
        var runner = await PairedAsync();
        await AskAsync(runner, "Follow the deployment");
        var run = await runner.NextRunAsync();
        var taskId = await SeedExecutingTaskAsync();
        var told = new Told();

        await using var mcp = await runner.ConnectMcpAsync(run["runToken"]!.GetValue<string>(), relaysProgress: relaysProgress);

        var answer = await mcp.CallToolAsync(McpTools.WaitTask, Args(new { taskId, untilDone = true, waitSeconds = 2 }), told);

        answer.IsError.GetValueOrDefault().ShouldBeFalse(TextOf(answer));
        answer.StructuredContent!.Value.GetProperty("data").GetProperty("state").GetString().ShouldBe("Executing");
        told.Messages.ShouldBe(relaysProgress ? ["Executing"] : []);
    }

    private sealed class Told : IProgress<ModelContextProtocol.ProgressNotificationValue>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

        public string[] Messages => _messages.ToArray();

        public void Report(ModelContextProtocol.ProgressNotificationValue value) => _messages.Enqueue(value.Message);
    }

    private async Task<int> SeedExecutingTaskAsync()
    {
        var task = new Squid.Core.Persistence.Entities.Deployments.ServerTask
        {
            Name = $"local wait {Guid.NewGuid():N}"[..24], Description = "local wait", QueueTime = DateTimeOffset.UtcNow, StartTime = DateTimeOffset.UtcNow, State = "Executing", ServerTaskType = "Deploy", ProjectId = _world.ProjectId, EnvironmentId = _world.EnvironmentId, SpaceId = 1,
            LastModifiedDate = DateTimeOffset.UtcNow, BusinessProcessState = "Queued", StateOrder = 1, Weight = 1, BatchId = 0, JSON = string.Empty, ServerNodeId = Guid.NewGuid(), DataVersion = []
        };

        await _fixture.Run<SquidDbContext>(async db =>
        {
            db.Set<Squid.Core.Persistence.Entities.Deployments.ServerTask>().Add(task);

            await db.SaveChangesAsync();
        });

        return task.Id;
    }

    // ── A deployment that waits for the person ──────────────────────────────

    [Fact]
    public async Task ADeployment_WaitsForThePerson_ThenTheServerAppliesItOnce_AndTheRunnerIsToldHowItWent()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner, "Deploy Web Shop 1.0.0 to Development");
        var run = await runner.NextRunAsync();

        await using var mcp = await runner.ConnectMcpAsync(run["runToken"]!.GetValue<string>());

        await runner.TextAsync(Guid.Parse(runId), 1, 1, "Previewing and applying. ");

        var apply = await PreviewAndApplyAsync(mcp);

        apply.IsError.ShouldBe(true);
        TextOf(apply).ShouldContain("approve", Case.Insensitive, "the harness is told the person was asked");

        (await DeploymentsAsync()).ShouldBe("0");

        var finished = await runner.FinishAsync(Guid.Parse(runId), 1, example: "finish-awaiting-approval");

        finished.Data!["status"]!.GetValue<string>().ShouldBe("AwaitingApproval");
        (await StatusOfAsync(conversation, runId)).ShouldBe("AwaitingApproval");

        var plan = await PendingPlanOfAsync(runId);
        var waiting = await ReadStreamAsyncUntilAsync(conversation, runId, "approval.requested");
        var requested = waiting.Single(e => e.Kind == "approval.requested").Payload!;

        requested["planId"]!.GetValue<string>().ShouldBe(plan);
        requested["confirmation"]!["operations"]![0]!["operationId"]!.GetValue<string>().ShouldBe("Deployment_CreateDeployment");
        requested["confirmation"]!["operations"]![0]!["details"]![1]!.GetValue<string>().ShouldBe("Prompted value \"Region\" = \"eu-west\"", "the values the harness chose are in what the person approves");

        // The run token died with its attempt.
        (await runner.McpRawAsync(run["runToken"]!.GetValue<string>(), "tools/list", example: "mcp-unauthorized")).Status.ShouldBe(HttpStatusCode.Unauthorized);

        // The runner is not asked again while the person decides.
        (await runner.WorkAsync(wait: 0)).Data!["run"].ShouldBeNull();

        await DecideAsync(plan, "approve");

        var resumed = await runner.NextRunAsync(seconds: 45, example: "work-run-approval");

        resumed["id"]!.GetValue<string>().ShouldBe(runId);
        resumed["attempt"]!.GetValue<int>().ShouldBe(3, "the server's own worker settled it as attempt 2");
        resumed["input"]!["kind"]!.GetValue<string>().ShouldBe("approval");
        resumed["input"]!["text"]!.GetValue<string>().ShouldStartWith($"The person approved plan {plan} in Squid, and Squid applied it.");
        resumed["runToken"]!.GetValue<string>().ShouldNotBe(run["runToken"]!.GetValue<string>());
        resumed["history"]!.AsArray().Select(h => h!["text"]!.GetValue<string>()).ShouldContain("Previewing and applying. ");
        (await DeploymentsAsync()).ShouldBe("1", "the approval deploys once, by the server");
        (await ScalarAsync(_fixture, $"SELECT status FROM plan_approval WHERE plan_id = '{plan}'")).ShouldBe("4", "consumed by the server's apply");

        (await runner.TextAsync(Guid.Parse(runId), 3, 1, "The deployment is under way.")).Status.ShouldBe(HttpStatusCode.OK);
        (await runner.FinishAsync(Guid.Parse(runId), 3)).Data!["status"]!.GetValue<string>().ShouldBe("Completed");
        (await StatusOfAsync(conversation, runId)).ShouldBe("Completed");

        var events = await ReadStreamAsync(conversation, runId);

        events.Single(e => e.Kind == "approval.decided").Payload!["outcome"]!.GetValue<string>().ShouldBe("approved");
        events.Select(e => e.Kind).ShouldContain("run.resumed");
        events.Count(e => e.Kind == "tool.finished" && e.Payload!["name"]!.GetValue<string>() == McpTools.ApplyPlan).ShouldBe(1);
        Text(events).ShouldBe("Previewing and applying. The deployment is under way.");
        events.Last().Payload!["status"]!.GetValue<string>().ShouldBe("Completed");

        var tools = (await MessagesAsync(conversation)).Where(m => m["role"]!.GetValue<string>() == "tool").ToList();

        tools.Count.ShouldBe(2, "the preview's and the apply's: the waiting placeholder was replaced, not followed by a second result");
        tools.Select(m => m["text"]!.GetValue<string>()).ShouldNotContain(t => t.Contains("Waiting for the person"));
        (await MessagesAsync(conversation)).Select(m => m["role"]!.GetValue<string>()).ShouldBe(["user", "assistant", "tool", "tool", "assistant"]);
    }

    // The runner learns from the answers it already gets that the turn can end now (finishing it completed pauses the run and shows the card): the status stays Running.
    [Fact]
    public async Task OnceAnApplyWaits_TheHeartbeatAndTheTextAnswerAwaitingApproval_WithTheStatusStillRunning()
    {
        var runner = await PairedAsync();
        var (_, runId) = await AskAsync(runner, "Deploy Web Shop 1.0.0 to Development");
        var run = await runner.NextRunAsync();

        await using var mcp = await runner.ConnectMcpAsync(run["runToken"]!.GetValue<string>());

        (await runner.HeartbeatAsync(Guid.Parse(runId), 1)).Data!["awaitingApproval"]!.GetValue<bool>().ShouldBeFalse();
        (await PreviewAndApplyAsync(mcp)).IsError.ShouldBe(true);

        var heartbeat = await runner.HeartbeatAsync(Guid.Parse(runId), 1, example: "heartbeat-awaiting-approval");
        var text = await runner.TextAsync(Guid.Parse(runId), 1, 1, "Waiting for you. ");

        (heartbeat.Data!["status"]!.GetValue<string>(), heartbeat.Data["awaitingApproval"]!.GetValue<bool>()).ShouldBe(("Running", true));
        (text.Data!["status"]!.GetValue<string>(), text.Data["awaitingApproval"]!.GetValue<bool>()).ShouldBe(("Running", true));
        (await runner.FinishAsync(Guid.Parse(runId), 1)).Data!["status"]!.GetValue<string>().ShouldBe("AwaitingApproval");
    }

    [Fact]
    public async Task OnceAnApplyWaits_ASecondApplyOfTheTurn_IsNotRun_AndIsToldWhy()
    {
        var runner = await PairedAsync();
        var (_, runId) = await AskAsync(runner, "Deploy Web Shop 1.0.0 to Development");
        var run = await runner.NextRunAsync();

        await using var mcp = await runner.ConnectMcpAsync(run["runToken"]!.GetValue<string>());

        (await PreviewAndApplyAsync(mcp)).IsError.ShouldBe(true);

        var again = await mcp.CallToolAsync(McpTools.ApplyPlan, Args(new { token = "ignored" }));

        again.IsError.ShouldBe(true);
        TextOf(again).ShouldBe(AssistantRunToolCallsText.ApplyAlreadyWaiting);
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM plan_approval WHERE run_id = '{runId}'")).ShouldBe("1", "the person is asked once");
        (await DeploymentsAsync()).ShouldBe("0");
    }

    [Fact]
    public async Task ARejection_DeploysNothing_AndTheRunnerIsTold()
    {
        var (runner, conversation, runId, plan) = await WaitingDeploymentAsync();

        await DecideAsync(plan, "reject");

        var resumed = await runner.NextRunAsync(seconds: 45);

        resumed["input"]!["kind"]!.GetValue<string>().ShouldBe("approval");
        resumed["input"]!["text"]!.GetValue<string>().ShouldStartWith($"About plan {plan}: The person rejected this plan, so nothing was applied.");
        (await DeploymentsAsync()).ShouldBe("0");

        await runner.TextAsync(Guid.Parse(runId), 3, 1, "The person said no.");
        await runner.FinishAsync(Guid.Parse(runId), 3);
        await WaitForStatusAsync(conversation, runId, "Completed");

        (await ReadStreamAsync(conversation, runId)).Single(e => e.Kind == "approval.decided").Payload!["outcome"]!.GetValue<string>().ShouldBe("rejected");
    }

    [Fact]
    public async Task AnApprovalThatExpires_DeploysNothing_AndTheRunnerIsToldItExpired()
    {
        var (runner, conversation, runId, plan) = await WaitingDeploymentAsync();

        await SqlAsync($"UPDATE plan_approval SET expires_at = now() - interval '1 second' WHERE plan_id = '{plan}'");
        await SqlAsync($"UPDATE assistant_run SET awaiting_until = now() - interval '1 second' WHERE id = '{runId}'");

        var resumed = await runner.NextRunAsync(seconds: 45);

        resumed["input"]!["text"]!.GetValue<string>().ShouldContain("expired");
        (await DeploymentsAsync()).ShouldBe("0");

        await runner.FinishAsync(Guid.Parse(runId), 3);
        await WaitForStatusAsync(conversation, runId, "Completed");

        (await ReadStreamAsync(conversation, runId)).Single(e => e.Kind == "approval.decided").Payload!["outcome"]!.GetValue<string>().ShouldBe("expired");
        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/plans/{plan}/approve", new { })).Status.ShouldNotBe(HttpStatusCode.OK, "an expired approval cannot be approved afterwards");
    }

    [Fact]
    public async Task CancellingAWaitingRun_EndsItCancelled_RejectsItsApproval_AndNothingIsDeployed()
    {
        var (runner, conversation, runId, plan) = await WaitingDeploymentAsync();

        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{runId}/cancel", new { })).Status.ShouldBe(HttpStatusCode.OK);
        (await StatusOfAsync(conversation, runId)).ShouldBe("Cancelled");
        (await ScalarAsync(_fixture, $"SELECT status FROM plan_approval WHERE plan_id = '{plan}'")).ShouldBe("3");
        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/plans/{plan}/approve", new { })).Status.ShouldNotBe(HttpStatusCode.OK);
        (await DeploymentsAsync()).ShouldBe("0");
        (await runner.WorkAsync(wait: 0)).Data!["run"].ShouldBeNull();
    }

    // A conversation whose run previewed and applied a deployment and now waits for the person.
    private async Task<(FakeRunner Runner, string Conversation, string RunId, string Plan)> WaitingDeploymentAsync()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner, "Deploy Web Shop 1.0.0 to Development");
        var run = await runner.NextRunAsync();

        await using (var mcp = await runner.ConnectMcpAsync(run["runToken"]!.GetValue<string>())) await PreviewAndApplyAsync(mcp);

        (await runner.FinishAsync(Guid.Parse(runId), 1)).Data!["status"]!.GetValue<string>().ShouldBe("AwaitingApproval");

        return (runner, conversation, runId, await PendingPlanOfAsync(runId));
    }

    // The stream of a run that has not ended ends only when it does; the events so far are read by cutting the stream after the first event of the kind asked for.
    private async Task<List<SseEvent>> ReadStreamAsyncUntilAsync(string conversation, string run, string kind)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Base}/{conversation}/runs/{run}/events?after=0");

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _person.Jwt);

        using var response = await _fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        var events = new List<SseEvent>();
        string current = null;

        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.StartsWith("event: ")) current = line[7..];
            else if (line.StartsWith("data: "))
            {
                events.Add(new SseEvent(current, JsonNode.Parse(line[6..])!["payload"]));

                if (current == kind) return events;
            }
        }

        return events;
    }

    // ── The harness tries to confirm its own plan ───────────────────────────

    [Fact]
    public async Task AHarnessThatSendsConfirmedPlanIdItself_DeploysNothing_ItsWordCountsForNothing()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner, "Deploy Web Shop 1.0.0 to Development");
        var run = await runner.NextRunAsync();

        await using var mcp = await runner.ConnectMcpAsync(run["runToken"]!.GetValue<string>());

        var preview = await mcp.CallToolAsync(McpTools.PlanDeploy, Args(DeployArguments()));
        var applyWith = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(ApplyWithOf(TextOf(preview)))!;
        var planId = _fixture.Services.GetRequiredService<Squid.Core.Services.Plans.PlanTokenCodec>().Read(applyWith["token"].GetString(), DateTimeOffset.UtcNow).Id;
        var forged = applyWith.ToDictionary(p => p.Key, p => (object)p.Value);

        forged["confirmedPlanId"] = planId;
        forged["confirmationMethod"] = "resend";

        var apply = await mcp.CallToolAsync(McpTools.ApplyPlan, forged);

        apply.IsError.ShouldBe(true);
        (await DeploymentsAsync()).ShouldBe("0", "a harness's own confirmation is no confirmation");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM plan_approval WHERE run_id = '{runId}' AND status = 1")).ShouldBe("1", "the person was asked instead");

        (await runner.FinishAsync(Guid.Parse(runId), 1)).Data!["status"]!.GetValue<string>().ShouldBe("AwaitingApproval");
        (await DeploymentsAsync()).ShouldBe("0");
        _ = conversation;
    }

    [Fact]
    public async Task AToolThatIsNotOnTheAllowlist_IsNotListed_AndACallToItDoesNothing()
    {
        var runner = await PairedAsync();
        var (_, runId) = await AskAsync(runner);
        var run = await runner.NextRunAsync();
        var token = run["runToken"]!.GetValue<string>();

        await using var mcp = await runner.ConnectMcpAsync(token);

        (await mcp.ListToolsAsync()).Select(t => t.Name).ShouldNotContain(McpTools.PreparePackageUpload);

        var direct = await mcp.CallToolAsync(McpTools.PreparePackageUpload, Args(new { fileName = "x.zip" }));

        direct.IsError.ShouldBe(true);
        TextOf(direct).ShouldBe("Not available: the assistant may only use the tools it was given.");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM assistant_run_tool_call WHERE run_id = '{runId}' AND name = '{McpTools.PreparePackageUpload}'")).ShouldBe("1", "it is recorded");
    }

    // ── Cancel ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task APersonStopping_ARunningRun_IsToldToTheRunner_WhoStopsItsHarness_AndFinishesCancelled()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner);
        var run = await runner.NextRunAsync();

        (await runner.HeartbeatAsync(Guid.Parse(runId), 1)).Data!["status"]!.GetValue<string>().ShouldBe("Running");
        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{runId}/cancel", new { })).Status.ShouldBe(HttpStatusCode.OK);
        (await StatusOfAsync(conversation, runId)).ShouldBe("Cancelling");
        (await runner.HeartbeatAsync(Guid.Parse(runId), 1, example: "heartbeat-cancelling")).Data!["status"]!.GetValue<string>().ShouldBe("Cancelling");
        (await runner.TextAsync(Guid.Parse(runId), 1, 1, "partial")).Data!["status"]!.GetValue<string>().ShouldBe("Cancelling");
        (await runner.FinishAsync(Guid.Parse(runId), 1, outcome: "cancelled", example: "finish-cancelled")).Data!["status"]!.GetValue<string>().ShouldBe("Cancelled");
        (await StatusOfAsync(conversation, runId)).ShouldBe("Cancelled");
        (await runner.HeartbeatAsync(Guid.Parse(runId), 1, example: "heartbeat-lost")).Data!["status"]!.GetValue<string>().ShouldBe("Lost");
        _ = run;
    }

    [Fact]
    public async Task AQueuedRun_IsCancelledAtOnce_AndNeverHandedToTheRunner()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner);

        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{runId}/cancel", new { })).Status.ShouldBe(HttpStatusCode.OK);

        (await StatusOfAsync(conversation, runId)).ShouldBe("Cancelled");
        (await runner.WorkAsync(wait: 0)).Data!["run"].ShouldBeNull();
    }

    // ── A computer that stops and comes back ────────────────────────────────

    [Fact]
    public async Task ARunnerThatVanished_LosesTheRun_TakesItAgainAsANewAttempt_AndTheOldAttemptCanDoNothing()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner);
        var first = await runner.NextRunAsync();
        var firstToken = first["runToken"]!.GetValue<string>();

        await runner.TextAsync(Guid.Parse(runId), 1, 1, "half an answer");
        await SqlAsync($"UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = '{runId}'");

        (await runner.McpRawAsync(firstToken, "tools/list")).Status.ShouldBe(HttpStatusCode.Unauthorized, "the lease ran out: the attempt no longer holds the run");

        var second = await runner.NextRunAsync();

        second["id"]!.GetValue<string>().ShouldBe(runId);
        second["attempt"]!.GetValue<int>().ShouldBe(2);
        second["input"]!["text"]!.GetValue<string>().ShouldBe("What environments exist?");
        second["runToken"]!.GetValue<string>().ShouldNotBe(firstToken);

        (await runner.McpRawAsync(firstToken, "tools/list")).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await runner.TextAsync(Guid.Parse(runId), 1, 2, "stale", example: "text-lost")).Data!["status"]!.GetValue<string>().ShouldBe("Lost");
        (await runner.HeartbeatAsync(Guid.Parse(runId), 1)).Data!["status"]!.GetValue<string>().ShouldBe("Lost");
        (await runner.FinishAsync(Guid.Parse(runId), 1, example: "finish-lost")).Data!["status"]!.GetValue<string>().ShouldBe("Lost");
        (await StatusOfAsync(conversation, runId)).ShouldBe("Running");

        await runner.TextAsync(Guid.Parse(runId), 2, 1, "the whole answer");
        (await runner.FinishAsync(Guid.Parse(runId), 2)).Data!["status"]!.GetValue<string>().ShouldBe("Completed");

        (await MessagesAsync(conversation)).Last()["text"]!.GetValue<string>().ShouldBe("the whole answer", "the dead attempt's half answer was never part of it");
        (await ReadStreamAsync(conversation, runId)).Select(e => e.Kind).ShouldContain("run.resumed");
    }

    // A runner at its limit asks for no more work and only heartbeats and sends text: every call counts as a sign of life.
    [Fact]
    public async Task EveryCallOfARunner_IsASignOfLife_NotOnlyItsRequestForWork()
    {
        var runner = await PairedAsync();
        var (_, runId) = await AskAsync(runner);

        await runner.NextRunAsync();
        await SqlAsync($"UPDATE assistant_runner SET last_seen_date = now() - interval '5 minutes' WHERE id = '{runner.Id}'");

        async Task<bool> OnlineAsync() => (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Runners)).Data!["items"]!.AsArray().Single(i => i!["id"]!.GetValue<string>() == runner.Id.ToString())!["online"]!.GetValue<bool>();

        (await OnlineAsync()).ShouldBeFalse();
        await runner.HeartbeatAsync(Guid.Parse(runId), 1);
        (await OnlineAsync()).ShouldBeTrue("a heartbeat is enough");

        await SqlAsync($"UPDATE assistant_runner SET last_seen_date = now() - interval '5 minutes' WHERE id = '{runner.Id}'");
        await runner.TextAsync(Guid.Parse(runId), 1, 1, "x");
        (await OnlineAsync()).ShouldBeTrue("so is a piece of text");
    }

    // ── Removed in the middle ───────────────────────────────────────────────

    [Fact]
    public async Task ARemovedComputer_EndsItsRunAtOnce_AsRunnerRevoked_AndItsRunTokenIsDead()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner);
        var run = await runner.NextRunAsync();
        var token = run["runToken"]!.GetValue<string>();

        (await runner.McpRawAsync(token, "tools/list", example: "mcp-tools-list")).Status.ShouldBe(HttpStatusCode.OK);
        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Runners}/{runner.Id}")).Status.ShouldBe(HttpStatusCode.OK);

        var ended = await RunOfAsync(conversation, runId);

        ended["status"]!.GetValue<string>().ShouldBe("Failed");
        ended["errorKind"]!.GetValue<string>().ShouldBe("RunnerRevoked");
        (await runner.McpRawAsync(token, "tools/list")).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await runner.TextAsync(Guid.Parse(runId), 1, 1, "x", example: "text-revoked")).ErrorKind.ShouldBe("RunnerRevoked");
        (await runner.FinishAsync(Guid.Parse(runId), 1, example: "finish-revoked")).ErrorKind.ShouldBe("RunnerRevoked");
        (await ReadStreamAsync(conversation, runId)).Select(e => e.Kind).TakeLast(2).ShouldBe(["run.failed", "run.finished"]);
    }

    // ── A computer that is not online ───────────────────────────────────────

    [Fact]
    public async Task AMessageForAComputerThatIsNotOnline_WaitsInTheQueue_ThenFailsAsRunnerOffline()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner);

        (await StatusOfAsync(conversation, runId)).ShouldBe("Queued", "it waits: the computer may come back");

        await SqlAsync($"UPDATE assistant_runner SET last_seen_date = now() - interval '10 minutes' WHERE id = '{runner.Id}'");
        await SqlAsync($"UPDATE assistant_run SET queued_date = now() - interval '3 minutes' WHERE id = '{runId}'");
        await WaitForStatusAsync(conversation, runId, "Failed", seconds: 60);

        var failed = await RunOfAsync(conversation, runId);

        failed["errorKind"]!.GetValue<string>().ShouldBe("RunnerOffline");
        _examples.Record("run-failed-runner-offline", HttpMethod.Get, $"{Base}/{conversation}/runs/{runId}", "Authorization", false, null, new RunnerReply(HttpStatusCode.OK, new JsonObject { ["code"] = 200, ["msg"] = "Success", ["data"] = failed.DeepClone() }, string.Empty));
        (await ReadStreamAsync(conversation, runId)).Select(e => e.Kind).TakeLast(2).ShouldBe(["run.failed", "run.finished"]);
    }

    [Fact]
    public async Task ARunnerThatComesBackInTime_IsHandedTheRun()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner);

        await SqlAsync($"UPDATE assistant_run SET queued_date = now() - interval '90 seconds' WHERE id = '{runId}'");

        (await runner.NextRunAsync())["id"]!.GetValue<string>().ShouldBe(runId);
        _ = conversation;
    }

    // ── Adversarial: whose run, which credential ────────────────────────────

    [Fact]
    public async Task AnotherPersonsRunner_NeverReceivesMyRun_AndCannotWriteToIt()
    {
        var mine = await PairedAsync(_person, "mine");
        var theirs = await PairedAsync(_other, "theirs");
        var (conversation, runId) = await AskAsync(mine);
        var stolen = await theirs.WorkAsync(wait: 0);

        stolen.Data!["run"].ShouldBeNull("it is not their computer's conversation");

        var run = await mine.NextRunAsync();

        foreach (var reply in new[] { await theirs.TextAsync(Guid.Parse(runId), 1, 1, "I am not the runner of this run"), await theirs.HeartbeatAsync(Guid.Parse(runId), 1), await theirs.FinishAsync(Guid.Parse(runId), 1) })
        {
            reply.Status.ShouldBe(HttpStatusCode.OK, reply.Raw);
            reply.Data!["status"]!.GetValue<string>().ShouldBe("Lost");
        }

        (await StatusOfAsync(conversation, runId)).ShouldBe("Running", "nothing the other computer sent changed it");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM assistant_run_text WHERE run_id = '{runId}'")).ShouldBe("0");

        (await mine.FinishAsync(Guid.Parse(runId), 1)).Data!["status"]!.GetValue<string>().ShouldBe("Completed");
        _ = run;
    }

    [Fact]
    public async Task ARunToken_WorksOnMcpOnly_NotOnTheRunnerProtocol_NorAnyRestEndpoint()
    {
        var runner = await PairedAsync();

        await AskAsync(runner);

        var run = await runner.NextRunAsync();
        var token = run["runToken"]!.GetValue<string>();
        var runId = run["id"]!.GetValue<string>();
        var elsewhere = new (HttpMethod Method, string Path)[]
        {
            (HttpMethod.Get, $"{Runners}/me/work?wait=0"), (HttpMethod.Put, $"{Runners}/me"), (HttpMethod.Post, $"{Runners}/me/runs/{runId}/finish"), (HttpMethod.Post, $"{Runners}/me/runs/{runId}/text"), (HttpMethod.Get, $"{Base}/availability"), (HttpMethod.Get, Base),
            (HttpMethod.Get, "/api/v2/agents/context"), (HttpMethod.Get, "/api/v2/spaces"), (HttpMethod.Get, Runners), (HttpMethod.Post, $"{Runners}/pairings"), (HttpMethod.Post, "/api/v2/package-uploads/anything")
        };

        foreach (var (method, path) in elsewhere)
        {
            foreach (var (header, value) in new[] { ("X-Squid-Run-Token", token), ("Authorization", $"Bearer {token}"), ("X-API-KEY", token), ("X-Squid-Runner-Token", token) })
            {
                using var request = new HttpRequestMessage(method, path) { Content = method == HttpMethod.Get ? null : new StringContent("{}", Encoding.UTF8, "application/json") };

                request.Headers.TryAddWithoutValidation(header, value);
                request.Headers.TryAddWithoutValidation("X-Space-Id", "1");

                using var response = await _fixture.Client.SendAsync(request);

                response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"{method} {path} with the run token in {header}: {await response.Content.ReadAsStringAsync()}");
            }
        }

        // And on /mcp, only in its own header: anywhere else it is no credential.
        foreach (var header in new[] { "Authorization", "X-API-KEY", "X-Squid-Runner-Token" }) (await runner.McpRawAsync(token, "tools/list", credentialHeader: header)).Status.ShouldBe(HttpStatusCode.Unauthorized, header);

        (await runner.McpRawAsync(token, "tools/list")).Status.ShouldBe(HttpStatusCode.OK);
        (await runner.McpRawAsync(runner.Token, "tools/list")).Status.ShouldBe(HttpStatusCode.Unauthorized, "the runner token is no run token");
        (await runner.McpRawAsync("sqt_" + new string('a', 43), "tools/list")).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ARunTokenThatWasHandedOver_AfterTheRunFinished_IsDead()
    {
        var runner = await PairedAsync();
        var (_, runId) = await AskAsync(runner);
        var run = await runner.NextRunAsync();
        var token = run["runToken"]!.GetValue<string>();

        (await runner.McpRawAsync(token, "tools/list")).Status.ShouldBe(HttpStatusCode.OK);

        await runner.FinishAsync(Guid.Parse(runId), 1);

        (await runner.McpRawAsync(token, "tools/list")).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WhenAgentsAreDisabledInTheSpace_TheRunIsEndedWhereItWasClaimed_AndNoTokenWorks()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner);
        var run = await runner.NextRunAsync();
        var token = run["runToken"]!.GetValue<string>();

        await SetAgentAccessAsync(_fixture, _administrator, 1, 3);

        try
        {
            (await runner.McpRawAsync(token, "tools/list")).Status.ShouldBe(HttpStatusCode.Unauthorized, "everything is checked again when the token is used");
            (await runner.FinishAsync(Guid.Parse(runId), 1)).Status.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            await SetAgentAccessAsync(_fixture, _administrator, 1, 1);
        }

        _ = conversation;
    }

    // ── Runs that never end, and what happened is kept ──────────────────────

    private async Task<string> ShapeOfAsync(string conversation) => string.Join(" | ", (await MessagesAsync(conversation)).Select(m => m["role"]!.GetValue<string>() switch
    {
        "assistant" => $"assistant:{m["text"]?.GetValue<string>() ?? "-"}[{m["toolCalls"]!.AsArray().Count}]",
        "tool" => "tool",
        _ => "user"
    }));

    [Fact]
    public async Task AComputerThatWentAwayInTheMiddleOfAnAnswer_EndsTheRunAsRunnerOffline_AndKeepsWhatItDid()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner);
        var run = await runner.NextRunAsync();

        await using (var mcp = await runner.ConnectMcpAsync(run["runToken"]!.GetValue<string>())) await mcp.CallToolAsync(McpTools.GetContext);

        await runner.TextAsync(Guid.Parse(runId), 1, 1, "Let me look. ");
        await SqlAsync($"UPDATE assistant_run SET lease_until = now() - interval '1 second' WHERE id = '{runId}'");
        await SqlAsync($"UPDATE assistant_runner SET last_seen_date = now() - interval '10 minutes' WHERE id = '{runner.Id}'");
        await WaitForStatusAsync(conversation, runId, "Failed", seconds: 60);

        var ended = await RunOfAsync(conversation, runId);

        ended["errorKind"]!.GetValue<string>().ShouldBe("RunnerOffline");
        ended["errorMessage"]!.GetValue<string>().ShouldStartWith("Your computer went offline while it was answering");
        (await ShapeOfAsync(conversation)).ShouldBe("user | assistant:-[1] | tool | assistant:Let me look. [0]");
    }

    [Fact]
    public async Task WhenAnAdministratorSwitchesMyComputerOff_RunsInFlightEnd_WhetherQueuedOrRunning_AndNothingStaysRunning()
    {
        var runner = await PairedAsync();
        var (queuedConversation, queuedRun) = await AskAsync(runner, "queued");
        var (runningConversation, runningRun) = await AskAsync(runner, "running");

        await runner.NextRunAsync();
        await runner.NextRunAsync();

        var third = await AskAsync(runner, "waiting for a computer that is busy");

        (await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, "/api/v2/assistant-engine-settings", new { allowLocalEngines = false })).Status.ShouldBe(HttpStatusCode.OK);

        try
        {
            foreach (var (conversation, run) in new[] { (queuedConversation, queuedRun), (runningConversation, runningRun), third })
            {
                await WaitForStatusAsync(conversation, run, "Failed", seconds: 60);

                var ended = await RunOfAsync(conversation, run);

                ended["errorKind"]!.GetValue<string>().ShouldBe("AssistantDisabled");
            }
        }
        finally
        {
            await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, "/api/v2/assistant-engine-settings", new { allowLocalEngines = true });
        }
    }

    [Fact]
    public async Task AHarnessThatCrashesAfterTheApplyAskedForApproval_LeavesNoCardWaiting_AndNothingIsDeployed()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner, "Deploy Web Shop 1.0.0 to Development");
        var run = await runner.NextRunAsync();

        await using (var mcp = await runner.ConnectMcpAsync(run["runToken"]!.GetValue<string>())) await PreviewAndApplyAsync(mcp);

        var plan = await PendingPlanOfAsync(runId);

        (await runner.FinishAsync(Guid.Parse(runId), 1, outcome: "failed", error: new { kind = "HarnessCrashed", message = "exited with 1" })).Data!["status"]!.GetValue<string>().ShouldBe("Failed");
        (await ScalarAsync(_fixture, $"SELECT status FROM plan_approval WHERE plan_id = '{plan}'")).ShouldBe("3", "the card is rejected: nothing waits for the person any more");
        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/plans/{plan}/approve", new { })).Status.ShouldNotBe(HttpStatusCode.OK);
        (await DeploymentsAsync()).ShouldBe("0");
        (await RunOfAsync(conversation, runId))["errorKind"]!.GetValue<string>().ShouldBe("HarnessCrashed");
    }

    [Fact]
    public async Task AStoppedRun_KeepsTheTextAndTheCallsTheHarnessMade_AfterAReload()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner);
        var run = await runner.NextRunAsync();

        await runner.TextAsync(Guid.Parse(runId), 1, 1, "Let me look. ");

        await using (var mcp = await runner.ConnectMcpAsync(run["runToken"]!.GetValue<string>())) await mcp.CallToolAsync(McpTools.GetContext);

        await runner.TextAsync(Guid.Parse(runId), 1, 2, "Now the rest");
        await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{runId}/cancel", new { });
        (await runner.FinishAsync(Guid.Parse(runId), 1, outcome: "cancelled")).Data!["status"]!.GetValue<string>().ShouldBe("Cancelled");

        (await ShapeOfAsync(conversation)).ShouldBe("user | assistant:Let me look. [1] | tool | assistant:Now the rest[0]");
    }

    [Fact]
    public async Task ATurnIsStoredInTheOrderItHappened_ThoughAllOfItsTextArrivedBeforeItsToolsFinished()
    {
        var runner = await PairedAsync();
        var (conversation, runId) = await AskAsync(runner);
        var run = await runner.NextRunAsync();

        await runner.TextAsync(Guid.Parse(runId), 1, 1, "Let me look.");

        await using (var mcp = await runner.ConnectMcpAsync(run["runToken"]!.GetValue<string>())) await mcp.CallToolAsync(McpTools.GetContext);

        await runner.TextAsync(Guid.Parse(runId), 1, 2, "There are 3 projects.");
        await runner.FinishAsync(Guid.Parse(runId), 1);

        var messages = await MessagesAsync(conversation);

        messages.Select(m => m["role"]!.GetValue<string>()).ShouldBe(["user", "assistant", "tool", "assistant"]);
        messages[1]["text"]!.GetValue<string>().ShouldBe("Let me look.");
        messages[3]["text"]!.GetValue<string>().ShouldBe("There are 3 projects.");
    }

    // ── Behaviours that must stay what they were ────────────────────────────

    [Fact]
    public async Task TheBuiltInAssistantStillNeedsItsModel_WhileALocalConversationDoesNot()
    {
        var builtin = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = 1 });

        builtin.Status.ShouldBe(HttpStatusCode.Conflict, builtin.Raw);
        builtin.Body!["errorKind"]!.GetValue<string>().ShouldBe("AssistantNotEnabled");

        var runner = await PairedAsync();

        (await AskAsync(runner)).Run.ShouldNotBeNullOrEmpty();
    }
}

/// <summary>The sentences of <c>AssistantRunToolCalls</c> the tests above read, so the E2E asserts the product's own words.</summary>
internal static class AssistantRunToolCallsText
{
    public const string ApplyAlreadyWaiting = Squid.Api.Assistant.Runners.AssistantRunToolCalls.ApplyAlreadyWaitingText;
}
