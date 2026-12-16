using System.Linq;
using Shouldly;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Squid.Api.Mcp;
using Squid.Core.Persistence;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.E2ETests.Routing.Feeds;
using Squid.Message.Models.Assistant;
using Xunit;
using static Squid.E2ETests.Assistant.AssistantTestSupport;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// High fidelity: a run that waits for a person's approval, through the real API host (hosted run worker, real tool executor and MCP tools, the real approval endpoints) on a real isolated Postgres, with a real Kestrel stub
/// as the model. The person asks to deploy release 1.0 to Dev; the stub previews the deployment and applies it; the apply is refused for want of approval and the run waits (AwaitingApproval, with an
/// <c>approval.requested</c> event carrying the server's own summary). The person approves over HTTP: the run applies, the deployment is created exactly once, the model's final answer streams and the run Completes. A
/// rejection, an expiry and a cancel each end without a deployment and the model is told; a worker that died after the apply still ends with exactly one deployment.
/// </summary>
[Trait("Category", "AssistantE2E")]
public class AssistantRunApprovalE2ETests : IClassFixture<ApiHostE2EFixture<AssistantRunApprovalE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/assistant-conversations";
    private const string Settings = "/api/v2/assistant-model-settings";

    private readonly ApiHostE2EFixture<AssistantRunApprovalE2ETests> _fixture;

    private RoutingCaller _administrator;
    private RoutingCaller _person;
    private int _personId;
    private StubModelServer _stub;
    private DeliveryWorld _world;
    private int _releaseId;

    public AssistantRunApprovalE2ETests(ApiHostE2EFixture<AssistantRunApprovalE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _administrator = await PackageCallers.AdministratorAsync(_fixture);
        _person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _personId = UserIdOf(_person);
        (_world, _releaseId) = await ReleaseWorldAsync(_fixture);
        _stub = await StubModelServer.StartAsync();

        await EnableAsync();
    }

    public async Task DisposeAsync() => await _stub.DisposeAsync();

    // The assistant is switched on for this stub through the real test-then-save flow; the stub's script is what the model does.
    private async Task EnableAsync()
    {
        var form = new { format = "openai-chat", endpoint = $"{_stub.Root}/v1", apiKey = StubModelServer.Key, model = "stub-model" };
        var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Settings}/connection-tests", form);

        tested.Data!["passed"]!.GetValue<bool>().ShouldBeTrue(tested.Raw);

        var saved = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, Settings, new { enabled = true, form.format, form.endpoint, form.apiKey, form.model, limits = new { maxConcurrentConversations = 3, maxTurnsPerRun = 10, maxOutputTokensPerTurn = 1024, maxRunDurationSeconds = 60 } });

        saved.Status.ShouldBe(HttpStatusCode.OK, saved.Raw);

        _stub.Script = DeployScript;

        lock (_stub.Bodies) _stub.Bodies.Clear();
    }

    private static int ToolMessages(JsonNode body) => body["messages"]!.AsArray().Count(m => m!["role"]!.GetValue<string>() == "tool");

    private static string LastToolText(JsonNode body) => body["messages"]!.AsArray().Last(m => m!["role"]!.GetValue<string>() == "tool")!["content"]!.GetValue<string>();

    // The model of the scenario: preview the deployment, apply what the preview says to apply with, then answer whatever the apply came back with.
    private StubTurn DeployScript(int n, JsonNode body) => ToolMessages(body) switch
    {
        0 => StubTurn.Call("Previewing. ", new StubToolCall("call_preview", McpTools.PlanDeploy, $"{{\"releaseId\":{_releaseId},\"environmentId\":{_world.EnvironmentId},\"formValues\":{{\"Region\":\"eu-west\"}},\"comments\":\"hotfix\"}}")),
        1 => StubTurn.Call("Applying. ", new StubToolCall("call_apply", McpTools.ApplyPlan, ApplyWithOf(LastToolText(body)))),
        _ => StubTurn.Say("Final answer: ", LastToolText(body).Contains("rejected") ? "the person said no." : LastToolText(body).Contains("expired") ? "the approval expired." : "the deployment is under way.")
    };

    private static string ApplyWithOf(string previewText) => previewText[(previewText.LastIndexOf("applyWith: ", StringComparison.Ordinal) + "applyWith: ".Length)..].Trim();

    private async Task<(string Conversation, string Run)> AskAsync()
    {
        var created = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = 1 });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        var conversation = created.Data!["id"]!.GetValue<string>();
        var sent = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = "deploy release 1.0 to Dev" });

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Raw);

        return (conversation, sent.Data!["run"]!["id"]!.GetValue<string>());
    }

    private async Task<string> StatusOfAsync(string conversation, string run) => (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversation}/runs/{run}")).Data!["status"]!.GetValue<string>();

    private async Task WaitForStatusAsync(string conversation, string run, string status, int seconds = 30)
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

    private async Task<string> PendingPlanOfAsync(string run) => (await ScalarAsync(_fixture, $"SELECT plan_id FROM plan_approval WHERE run_id = '{run}'"))!;

    private Task<string> DeploymentsAsync() => ScalarAsync(_fixture, $"SELECT count(*) FROM deployment WHERE release_id = {_releaseId} AND environment_id = {_world.EnvironmentId}");

    private Task<string> ApprovalStatusAsync(string plan) => ScalarAsync(_fixture, $"SELECT status FROM plan_approval WHERE plan_id = '{plan}'");

    private Task DecideAsync(string plan, string decision) => _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/plans/{plan}/{decision}", new { }).ContinueWith(t => t.Result.Status.ShouldBe(HttpStatusCode.OK, t.Result.Raw));

    private Task SqlAsync(string sql) => _fixture.Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync(sql));

    private static string Text(IEnumerable<SseEvent> events) => string.Concat(events.Where(e => e.Kind == "text.delta").Select(e => e.Payload!["text"]!.GetValue<string>()));

    // The person approves by name: the project, the release's version and the environment, read back from the rows the deployment is about.
    private async Task ShouldNameWhatIsApprovedAsync(JsonArray details)
    {
        var project = await ScalarAsync(_fixture, $"SELECT name FROM project WHERE id = {_world.ProjectId}");
        var version = await ScalarAsync(_fixture, $"SELECT version FROM release WHERE id = {_releaseId}");
        var environment = await ScalarAsync(_fixture, $"SELECT name FROM environment WHERE id = {_world.EnvironmentId}");

        details.Count.ShouldBeGreaterThan(0, "the confirmation says what is approved");
        details[0]!.GetValue<string>().ShouldBe($"Deploy release {version} of project \"{project}\" (#{_world.ProjectId}) to environment \"{environment}\" (#{_world.EnvironmentId})");
        details[1]!.GetValue<string>().ShouldBe("Prompted value \"Region\" = \"eu-west\"", "the values the model chose are in what the person approves");
        details[2]!.GetValue<string>().ShouldBe("Comments: \"hotfix\"");
    }

    // ── Approved ────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheRunWaits_WithTheServersConfirmation_ThenApplyingOnApproval_DeploysExactlyOnce_AndTheModelAnswers()
    {
        var (conversation, run) = await AskAsync();

        await WaitForStatusAsync(conversation, run, "AwaitingApproval");

        var plan = await PendingPlanOfAsync(run);

        (await DeploymentsAsync()).ShouldBe("0");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM assistant_run WHERE id = '{run}' AND lease_until IS NULL AND awaiting_plan_id = '{plan}' AND awaiting_tool_call_id = 'call_apply'")).ShouldBe("1");
        _stub.Bodies.Count.ShouldBe(2, "the model is not asked again while the person decides");

        await DecideAsync(plan, "approve");
        await WaitForStatusAsync(conversation, run, "Completed");

        var events = await ReadStreamAsync(conversation, run);
        var requested = events.Single(e => e.Kind == "approval.requested").Payload!;

        requested["planId"]!.GetValue<string>().ShouldBe(plan);
        requested["toolCallId"]!.GetValue<string>().ShouldBe("call_apply");
        requested["confirmation"]!["operations"]![0]!["operationId"]!.GetValue<string>().ShouldBe("Deployment_CreateDeployment");
        requested["confirmation"]!["planId"]!.GetValue<string>().ShouldBe(plan);
        await ShouldNameWhatIsApprovedAsync(requested["confirmation"]!["operations"]![0]!["details"]!.AsArray());
        events.Single(e => e.Kind == "approval.decided").Payload!["outcome"]!.GetValue<string>().ShouldBe("approved");
        events.Select(e => e.Kind).ShouldContain("run.resumed");
        events.Last().Kind.ShouldBe("run.finished");
        events.Last().Payload!["status"]!.GetValue<string>().ShouldBe("Completed");
        Text(events).ShouldEndWith("Final answer: the deployment is under way.");
        (await DeploymentsAsync()).ShouldBe("1", "the approval deploys once");
        (await ApprovalStatusAsync(plan)).ShouldBe("4", "the approval was consumed by the apply");

        var tools = (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{conversation}")).Data!["messages"]!.AsArray().Where(m => m!["role"]!.GetValue<string>() == "tool").ToList();

        tools.Count.ShouldBe(2, "the waiting placeholder was replaced, not followed by a second result");
        tools[1]!["text"]!.GetValue<string>().ShouldNotContain("Waiting for the person");
    }

    [Fact]
    public async Task AStreamOpenedWhileTheRunWaits_StaysOpen_AndDeliversTheDecisionAndTheResumedTurn()
    {
        var (conversation, run) = await AskAsync();

        await WaitForStatusAsync(conversation, run, "AwaitingApproval");

        var plan = await PendingPlanOfAsync(run);
        var stream = ReadStreamAsync(conversation, run);

        await Task.Delay(TimeSpan.FromSeconds(3));

        stream.IsCompleted.ShouldBeFalse("a waiting run is not an ended one: the stream stays open");

        await DecideAsync(plan, "approve");

        var events = await stream;

        events.Select(e => e.Kind).ShouldContain("approval.requested");
        events.Select(e => e.Kind).SkipWhile(k => k != "approval.requested").ShouldContain("approval.decided");
        Text(events).ShouldEndWith("Final answer: the deployment is under way.");
        events.Last().Payload!["status"]!.GetValue<string>().ShouldBe("Completed");
    }

    // ── Rejected, expired ───────────────────────────────────────────────────

    [Fact]
    public async Task ARejection_WakesTheRun_NothingIsDeployed_AndTheModelIsTold()
    {
        var (conversation, run) = await AskAsync();

        await WaitForStatusAsync(conversation, run, "AwaitingApproval");
        await DecideAsync(await PendingPlanOfAsync(run), "reject");
        await WaitForStatusAsync(conversation, run, "Completed");

        var events = await ReadStreamAsync(conversation, run);

        events.Single(e => e.Kind == "approval.decided").Payload!["outcome"]!.GetValue<string>().ShouldBe("rejected");
        Text(events).ShouldEndWith("Final answer: the person said no.");
        LastToolText(_stub.Bodies.Last()!).ShouldStartWith("The person rejected this plan");
        (await DeploymentsAsync()).ShouldBe("0");
    }

    [Fact]
    public async Task AnApprovalThatExpiresBeforeAnyoneDecides_WakesTheRun_NothingIsDeployed_AndTheModelIsTold()
    {
        var (conversation, run) = await AskAsync();

        await WaitForStatusAsync(conversation, run, "AwaitingApproval");

        var plan = await PendingPlanOfAsync(run);

        await SqlAsync($"UPDATE plan_approval SET expires_at = now() - interval '1 second' WHERE plan_id = '{plan}'");
        await SqlAsync($"UPDATE assistant_run SET awaiting_until = now() - interval '1 second' WHERE id = '{run}'");
        await WaitForStatusAsync(conversation, run, "Completed");

        var events = await ReadStreamAsync(conversation, run);

        events.Single(e => e.Kind == "approval.decided").Payload!["outcome"]!.GetValue<string>().ShouldBe("expired");
        Text(events).ShouldEndWith("Final answer: the approval expired.");
        (await DeploymentsAsync()).ShouldBe("0");

        var late = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/plans/{plan}/approve", new { });

        late.Status.ShouldNotBe(HttpStatusCode.OK, "an expired approval cannot be approved afterwards");
    }

    // ── Crash after the apply ───────────────────────────────────────────────

    [Fact]
    public async Task AWorkerThatDiedAfterTheApplyButBeforeSavingIt_IsTakenOver_AndTheDeploymentStillHappensExactlyOnce()
    {
        var (conversation, run) = await AskAsync();

        await WaitForStatusAsync(conversation, run, "AwaitingApproval");

        var plan = await PendingPlanOfAsync(run);
        var arguments = await ScalarAsync(_fixture, $"SELECT awaiting_arguments_json FROM assistant_run WHERE id = '{run}'");

        // The person's yes is recorded without waking the run (as if the worker that was to wake it never got to), and the worker "that died" makes the apply the resumed run would make: the deployment is created, the approval consumed.
        await SqlAsync($"UPDATE plan_approval SET status = 2, decided_by = {_personId}, decided_at = now() WHERE plan_id = '{plan}'");

        var applied = await ExecutorOf(_fixture).ExecuteAsync(new AssistantToolCall(_personId, 1, McpTools.ApplyPlan, arguments) { RunId = Guid.Parse(run) }, CancellationToken.None);

        applied.IsError.ShouldBeFalse(applied.Text);
        (await DeploymentsAsync()).ShouldBe("1");
        (await ApprovalStatusAsync(plan)).ShouldBe("4");

        // It died before writing anything: the run is Running under a lease that has run out, still carrying what it waited for.
        await SqlAsync($"UPDATE assistant_run SET status = 'Running', attempt = attempt + 1, lease_owner = 'dead-pod', lease_until = now() - interval '1 second' WHERE id = '{run}'");
        await WaitForStatusAsync(conversation, run, "Completed");

        var events = await ReadStreamAsync(conversation, run);

        events.Single(e => e.Kind == "approval.decided").Payload!["outcome"]!.GetValue<string>().ShouldBe("approved");
        Text(events).ShouldEndWith("Final answer: the deployment is under way.");
        (await DeploymentsAsync()).ShouldBe("1", "the second apply replayed what ran; it did not deploy again");
        LastToolText(_stub.Bodies.Last()!).ShouldNotContain("Waiting for the person");
    }

    // ── Cancel ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task CancellingAWaitingRun_EndsItCancelled_RejectsItsApproval_AndTheApprovalCannotBeApprovedAfterwards()
    {
        var (conversation, run) = await AskAsync();

        await WaitForStatusAsync(conversation, run, "AwaitingApproval");

        var plan = await PendingPlanOfAsync(run);
        var cancel = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/runs/{run}/cancel", new { });

        cancel.Status.ShouldBe(HttpStatusCode.OK, cancel.Raw);
        (await StatusOfAsync(conversation, run)).ShouldBe("Cancelled");
        (await ApprovalStatusAsync(plan)).ShouldBe("3");
        (await ScalarAsync(_fixture, $"SELECT decided_by IS NULL FROM plan_approval WHERE plan_id = '{plan}'")).ShouldBe("True");

        var events = await ReadStreamAsync(conversation, run);

        events.Last().Kind.ShouldBe("run.finished");
        events.Last().Payload!["status"]!.GetValue<string>().ShouldBe("Cancelled");

        var late = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/plans/{plan}/approve", new { });

        late.Status.ShouldNotBe(HttpStatusCode.OK, late.Raw);
        (await DeploymentsAsync()).ShouldBe("0");
    }

    [Fact]
    public async Task WhileAwaiting_ASecondMessageIsRefused_AsTheConversationsRunIsStillActive()
    {
        var (conversation, run) = await AskAsync();

        await WaitForStatusAsync(conversation, run, "AwaitingApproval");

        var second = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = "another thing" });

        second.Status.ShouldBe(HttpStatusCode.Conflict, second.Raw);
        second.Raw.ShouldContain("AssistantRunActive");
    }
}
