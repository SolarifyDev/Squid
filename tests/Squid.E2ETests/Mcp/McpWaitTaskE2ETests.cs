using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// High fidelity: an agent follows a real deployment with <c>squid_wait_task</c> over the official ModelContextProtocol C# client (Streamable
/// HTTP) against the production API host on real Kestrel, over a real, isolated Postgres database. The deployment is planned and applied over
/// MCP (a person's confirmation by resend), then run by the real <c>DeploymentTaskExecutor</c> (the fixture has no Hangfire server) with one
/// run-on-server Bash step executed by the real local process strategy. Repeated waits narrate it to completion: every log line exactly once
/// and in order (checked against the database), the step it is on, and a final answer that says it finished; a wait on a finished task answers
/// at once.
/// </summary>
[Trait("Category", "McpE2E")]
public class McpWaitTaskE2ETests : IClassFixture<KestrelApiHostE2EFixture<McpWaitTaskE2ETests>>, IAsyncLifetime
{
    private const string CurrentProtocol = "2026-07-28";
    private const string Policy = "/api/v2/spaces/agent-policy";
    private const string StepName = "Say hello";
    private const int MaxWaits = 40;

    private readonly KestrelApiHostE2EFixture<McpWaitTaskE2ETests> _fixture;
    private readonly DeliveryApi _api;

    private string _agentKey;
    private DeliveryCaller _administrator;
    private DeliveryWorld _world;

    public McpWaitTaskE2ETests(KestrelApiHostE2EFixture<McpWaitTaskE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

        _agentKey = await CreateAgentKeyAsync(owner.Jwt);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        _world = await DeliverySeed.CreateAsync(_fixture, $"mcp-wait-{Guid.NewGuid():N}");

        await SetPolicyAsync(1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task RepeatedWaits_NarrateARealDeployment_ToCompletion()
    {
        await AddRunOnServerStepAsync();

        await using var client = await ConnectAsync(_agentKey);
        var taskId = await DeployAsync(client);

        var run = _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None));
        var narration = await NarrateAsync(client, taskId);

        await run;

        var last = narration[^1];
        var lines = narration.SelectMany(w => Data(w)["newLines"]!.AsArray()).ToList();

        Data(last)["state"]!.GetValue<string>().ShouldBe("Success", Text(last));
        Data(last)["isCompleted"]!.GetValue<bool>().ShouldBeTrue();
        Structured(last)["nextStep"]!.GetValue<string>().ShouldContain("The task finished: Success");
        lines.Select(l => l!["sequenceNumber"]!.GetValue<long>()).ShouldBe(await LoggedSequenceNumbersAsync(taskId), "every line exactly once, in order");
        lines.Select(l => l!["messageText"]!.GetValue<string>()).ShouldContain(m => m.Contains("mcp-wait-step-output"));
        lines.Select(l => l!["messageText"]!.GetValue<string>()).ShouldContain("Deployment completed successfully");
        narration.FindIndex(w => HasLine(w, "mcp-wait-step-output-1")).ShouldBeLessThan(narration.FindIndex(w => HasLine(w, "mcp-wait-step-output-2")), "a step that runs on the server shows a line when it is printed, not when the step ends");
        Data(last)["currentStep"]!["name"]!.GetValue<string>().ShouldContain(StepName);
        Data(last)["currentStep"]!["index"]!.GetValue<int>().ShouldBe(1);
        narration.Take(narration.Count - 1).ShouldAllBe(w => Structured(w)["nextStep"]!.GetValue<string>().Contains("squid_wait_task again"));
    }

    [Fact]
    public async Task AWaitOnAFinishedTask_AnswersAtOnce_AndAMissingTaskIsRefused_AsTheLogReadIs()
    {
        await using var client = await ConnectAsync(_agentKey);
        var taskId = await DeployAsync(client);

        await _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var finished = await CallAsync(client, McpTools.WaitTask, new { taskId, afterSequenceNumber = long.MaxValue, waitSeconds = 20 });
        var missing = await CallAsync(client, McpTools.WaitTask, new { taskId = 987_654_321, waitSeconds = 1 }, expectError: true);
        var missingLog = await CallAsync(client, McpTools.GetTaskLog, new { taskId = 987_654_321 }, expectError: true);

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        Data(finished)["isCompleted"]!.GetValue<bool>().ShouldBeTrue();
        Data(finished)["newLines"]!.AsArray().ShouldBeEmpty();
        // A task names no space, so an id that matches none is evaluated with no space roles: refused exactly as the log read refuses it.
        Structured(missing)["code"]!.GetValue<int>().ShouldBe(Structured(missingLog)["code"]!.GetValue<int>());
        Structured(missing)["code"]!.GetValue<int>().ShouldBe(403);
    }

    // A client that sends a progress token hears the deployment on the very answer of its one call, before the call is over. The endpoint keeps no session for it, and a client of an earlier protocol gets the same.
    [Theory]
    [InlineData(CurrentProtocol)]
    [InlineData("2025-06-18")]
    public async Task AWaitForTheEnd_TellsAClientThatAsked_HowTheDeploymentGoes(string protocol)
    {
        await AddRunOnServerStepAsync();

        await using var client = await ConnectAsync(_agentKey, protocol);
        var taskId = await DeployAsync(client);
        var told = new Told();

        var run = _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None));
        var finished = await client.CallToolAsync(McpTools.WaitTask, new Dictionary<string, object> { ["taskId"] = taskId, ["untilDone"] = true, ["waitSeconds"] = 25 }, told);

        await run;

        Data(finished)["state"]!.GetValue<string>().ShouldBe("Success", Text(finished));
        told.All.ShouldContain(n => n.Message!.StartsWith($"Step 1: {StepName} — "), $"told: {string.Join(" | ", told.All.Select(n => n.Message))}");
        told.All.Select(n => n.Progress).ShouldBe(told.All.Select(n => n.Progress).Order().Distinct(), "the number only grows");
    }

    private sealed class Told : IProgress<ProgressNotificationValue>
    {
        private readonly List<ProgressNotificationValue> _all = [];

        public List<ProgressNotificationValue> All
        {
            get { lock (_all) return _all.ToList(); }
        }

        public void Report(ProgressNotificationValue value)
        {
            lock (_all) _all.Add(value);
        }
    }

    // The canonical REST route of the same read: an out-of-range wait is refused before any waiting.
    [Fact]
    public async Task TheRestRoute_Waits_AndRefusesAnOutOfRangeWait()
    {
        await using var client = await ConnectAsync(_agentKey);
        var taskId = await DeployAsync(client);

        var queued = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Get, $"/api/v2/tasks/{taskId}/progress?waitSeconds=1", null);
        var refused = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Get, $"/api/v2/tasks/{taskId}/progress?waitSeconds=26", null);

        queued.Status.ShouldBe(HttpStatusCode.OK, queued.Raw);
        queued.Data!["state"]!.GetValue<string>().ShouldBe("Pending");
        queued.Data!["isCompleted"]!.GetValue<bool>().ShouldBeFalse();
        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
    }

    // ── Narration ───────────────────────────────────────────────────────────

    // What an agent does: wait, tell the user, wait again from the cursor it was given, until the task finished.
    private static async Task<List<CallToolResult>> NarrateAsync(McpClient client, int taskId)
    {
        var narration = new List<CallToolResult>();
        long? cursor = null;

        while (narration.Count < MaxWaits)
        {
            var wait = await CallAsync(client, McpTools.WaitTask, cursor == null ? new { taskId, waitSeconds = 5 } : new { taskId, afterSequenceNumber = cursor, waitSeconds = 5 });

            narration.Add(wait);
            cursor = Data(wait)["nextSequenceNumber"]?.GetValue<long>();

            if (Data(wait)["isCompleted"]!.GetValue<bool>() && !Data(wait)["hasMoreLines"]!.GetValue<bool>()) return narration;
        }

        throw new InvalidOperationException($"task {taskId} did not finish within {MaxWaits} waits; last answer: {Text(narration[^1])}. Check its state with SELECT state FROM server_task WHERE id = {taskId}");
    }

    private async Task<int> DeployAsync(McpClient client)
    {
        var releaseId = await CreateReleaseAsync();
        var preview = await CallAsync(client, McpTools.PlanDeploy, new { releaseId, environmentId = _world.EnvironmentId });
        var applyWith = (JsonObject)Structured(preview)["applyWith"]!.DeepClone();
        var unconfirmed = await CallAsync(client, McpTools.ApplyPlan, applyWith, expectError: true);

        applyWith["confirmedPlanId"] = Structured(unconfirmed)["data"]!["planId"]!.GetValue<string>();

        var applied = await CallAsync(client, McpTools.ApplyPlan, applyWith);

        Structured(applied)["nextStep"]!.GetValue<string>().ShouldContain("squid_wait_task");

        return Data(applied)["operations"]![0]!["data"]!["taskId"]!.GetValue<int>();
    }

    private static bool HasLine(CallToolResult wait, string text) => Data(wait)["newLines"]!.AsArray().Any(l => l!["messageText"]!.GetValue<string>() == text);

    // ── Calls ───────────────────────────────────────────────────────────────

    private async Task<McpClient> ConnectAsync(string apiKey, string protocol = CurrentProtocol)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_fixture.BaseAddress, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = apiKey, ["X-Space-Id"] = "1" } });

        return await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = protocol });
    }

    private static async Task<CallToolResult> CallAsync(McpClient client, string tool, object arguments, bool expectError = false)
    {
        var given = JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(arguments));
        var result = await client.CallToolAsync(tool, given);

        result.IsError.GetValueOrDefault().ShouldBe(expectError, $"{tool}: {Text(result)}");

        return result;
    }

    private static JsonNode Data(CallToolResult result) => Structured(result)["data"]!;

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    // ── Seeding ─────────────────────────────────────────────────────────────

    private Task AddRunOnServerStepAsync() => _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var builder = new TestDataBuilder(repository, unitOfWork);
        var processId = await repository.QueryNoTracking<Project>(p => p.Id == _world.ProjectId).Select(p => p.DeploymentProcessId).SingleAsync();
        var step = await builder.CreateDeploymentStepAsync(processId, 1, StepName);

        await builder.CreateStepPropertiesAsync(step.Id, ("Squid.Action.RunOnServer", "true"));

        var action = await builder.CreateDeploymentActionAsync(step.Id, 1, StepName, actionType: "Squid.Script");

        await builder.CreateActionPropertiesAsync(action.Id, ("Squid.Action.Script.ScriptBody", "echo mcp-wait-step-output-1; sleep 2; echo mcp-wait-step-output-2"), ("Squid.Action.Script.Syntax", "Bash"));
    });

    private async Task<int> CreateReleaseAsync()
    {
        var release = await _api.PostAsync(_administrator, "/api/v2/releases", new { version = $"1.0.{Random.Shared.Next(1, 1_000_000)}", projectId = _world.ProjectId, channelId = _world.ChannelId });

        return release.Data?["id"]?.GetValue<int>() ?? throw new InvalidOperationException($"release was not created: {release.Raw}");
    }

    private async Task SetPolicyAsync(int access)
    {
        var set = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = access, mediumRiskMode = 1 });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/users/me/api-keys") { Content = new StringContent(JsonSerializer.Serialize(new { purpose = $"mcp wait e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }), Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, raw);

        return JsonNode.Parse(raw)!["data"]!["apiKey"]!.GetValue<string>();
    }

    private Task<List<long>> LoggedSequenceNumbersAsync(int taskId) => _fixture.Run<SquidDbContext, List<long>>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT sequence_number FROM server_task_log WHERE server_task_id = {taskId} ORDER BY sequence_number", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var numbers = new List<long>();

        while (await reader.ReadAsync()) numbers.Add(reader.GetInt64(0));

        return numbers;
    });
}
