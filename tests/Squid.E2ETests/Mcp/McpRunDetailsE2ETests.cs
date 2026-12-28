using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.Deployments.Variables;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Deployments.Variable;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// High fidelity: scenario (e) of the agent goal, driven by the official ModelContextProtocol C# client against the production API host on
/// real Kestrel over a real, isolated Postgres database, with the real executor (the fixture has no Hangfire server, so each run is started
/// here) running a manual intervention step and a run-on-server Bash step. The agent plans a deployment and is told which prompted variables it
/// needs; a sensitive one it writes out is refused, a <c>{"$secret": "new"}</c> one the person enters in Squid; the run pauses on the
/// intervention, the agent reads its instructions, options and responsible team, cannot answer it, the person does, and the agent follows the run
/// to the end with every step's status. No answer the agent gets ever holds the secret.
/// </summary>
[Trait("Category", "McpE2E")]
public class McpRunDetailsE2ETests : IClassFixture<KestrelApiHostE2EFixture<McpRunDetailsE2ETests>>, IAsyncLifetime
{
    private const string CurrentProtocol = "2026-07-28";
    private const string Policy = "/api/v2/spaces/agent-policy";
    private const string Instructions = "Check the smoke dashboard, then proceed";
    private const int MaxWaits = 40;

    private readonly KestrelApiHostE2EFixture<McpRunDetailsE2ETests> _fixture;
    private readonly DeliveryApi _api;
    private readonly List<string> _answers = [];

    private RoutingCaller _owner;
    private string _agentKey;
    private DeliveryCaller _administrator;
    private DeliveryWorld _world;
    private (int Id, string Name) _team;
    private int _variableSetId;

    public McpRunDetailsE2ETests(KestrelApiHostE2EFixture<McpRunDetailsE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _team = await NewestRoutingTeamAsync();
        _agentKey = await CreateAgentKeyAsync(_owner.Jwt);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        _world = await DeliverySeed.CreateAsync(_fixture, $"mcp-run-{Guid.NewGuid():N}");

        var set = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = 1, mediumRiskMode = 1 });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task AnAgent_IsToldWhatTheDeploymentAsks_FollowsEveryStep_AndLeavesTheInterruptionToThePerson()
    {
        var secret = $"pw-{Guid.NewGuid():N}";

        await SeedProcessAsync();
        await AddPromptsAsync(_variableSetId);

        var releaseId = await CreateReleaseAsync();
        await using var client = await ConnectAsync(_agentKey);

        var bare = await CallAsync(client, McpTools.PlanDeploy, Deploy(releaseId, null, null));

        Codes(bare).ShouldContain("PromptedVariableMissing");
        Structured(bare)["nextStep"]!.GetValue<string>().ShouldContain("sensitiveFormValues");
        Rich(bare)["promptedVariables"]!.AsArray().Select(p => (p!["name"]!.GetValue<string>(), p["isSensitive"]!.GetValue<bool>(), p["isMissing"]!.GetValue<bool>())).ShouldBe([("Db.Password", true, true), ("Region", false, true)], ignoreOrder: true);

        var writtenOut = await CallAsync(client, McpTools.PlanDeploy, Deploy(releaseId, new JsonObject { ["Region"] = "eu", ["Db.Password"] = "plain-value" }, null));

        Codes(writtenOut).ShouldContain("SecretInPlainArgument");

        var taskId = await ApplyWithAPersonsSecretAsync(client, releaseId, secret);

        await _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None));

        var paused = await WaitUntilAsync(client, taskId, w => Data(w)["hasPendingInterruptions"]!.GetValue<bool>());

        Structured(paused)["nextStep"]!.GetValue<string>().ShouldContain($"{McpTools.ListInterruptions} (taskId {taskId})");

        var listed = await CallAsync(client, McpTools.ListInterruptions, new JsonObject { ["taskId"] = taskId, ["spaceId"] = 1 });
        var interruption = Data(listed)["items"]![0]!;

        interruption["instructions"]!.GetValue<string>().ShouldBe(Instructions);
        interruption["options"]!.AsArray().Select(o => o!.GetValue<string>()).ShouldBe(["Proceed", "Abort"]);
        (interruption["responsibleTeams"]![0]!["id"]!.GetValue<int>(), interruption["responsibleTeams"]![0]!["name"]!.GetValue<string>()).ShouldBe(_team);
        interruption["createdDate"].ShouldNotBeNull();
        Structured(listed)["nextStep"]!.GetValue<string>().ShouldContain("you cannot");

        var interruptionId = interruption["id"]!.GetValue<int>();
        var byAgent = await new RoutingCaller(null, _agentKey).SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"/api/v2/interruptions/{interruptionId}/submission", new { values = new { Result = "Proceed" } });
        var byPerson = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/interruptions/{interruptionId}/submission", new { values = new { Result = "Proceed" } });

        (byAgent.Status, byAgent.Body!["errorKind"]!.GetValue<string>()).ShouldBe((HttpStatusCode.Forbidden, "HumanOnlyOperation"), byAgent.Raw);
        byPerson.Status.ShouldBe(HttpStatusCode.OK, byPerson.Raw);

        await _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None, resume: true));

        var finished = await WaitUntilAsync(client, taskId, w => Data(w)["isCompleted"]!.GetValue<bool>());
        var read = await CallAsync(client, McpTools.GetTask, new JsonObject { ["taskId"] = taskId });

        Data(finished)["state"]!.GetValue<string>().ShouldBe("Success", Text(finished));
        StepsOf(Data(finished)).ShouldBe([(1, "Success"), (2, "Success")]);
        StepsOf(Data(read)).ShouldBe([(1, "Success"), (2, "Success")]);
        Data(finished)["steps"]!.AsArray().ShouldAllBe(s => s!["endedAt"] != null && s["error"] == null);
        (await LogTextAsync(taskId)).ShouldContain($"password-length={secret.Length}", customMessage: "the run decrypted the value the person entered");
        _answers.ShouldAllBe(answer => !answer.Contains(secret), "no tool answer may hold the value");
        (await ScalarAsync($"SELECT count(*)::text FROM deployment d WHERE position('{secret}' in d.json) > 0")).ShouldBe("0", "the stored deployment holds it encrypted");
        (await ScalarAsync($"SELECT (position('\"EnforcePrompts\":true' in d.json) > 0)::text FROM deployment d WHERE d.task_id = {taskId}")).ShouldBe("true", "an agent's deployment refuses a missing prompt at run");
    }

    // What the UI sends: no prompt values. The deployment is created and runs as it always did (the missing prompts only logged), to the intervention.
    [Fact]
    public async Task APersonsDeployment_WithoutThePromptValues_RunsAsBefore()
    {
        await SeedProcessAsync();
        await AddPromptsAsync(_variableSetId);

        var releaseId = await CreateReleaseAsync();
        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/deployments", new { releaseId, environmentId = _world.EnvironmentId, formValues = new { } });

        created.Status.ShouldBe(HttpStatusCode.Created, created.Raw);

        var taskId = created.Data!["taskId"]!.GetValue<int>();

        await _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None));

        (await ScalarAsync($"SELECT state || ':' || has_pending_interruptions::text FROM server_task WHERE id = {taskId}")).ShouldBe("Paused:true", "it passed the prompt check and reached the manual intervention");
        created.Raw.ShouldNotContain("EnforcePrompts");
    }

    // ── The plan ────────────────────────────────────────────────────────────

    // The person enters the sensitive value on Squid's page; the agent previews again, then applies once the person confirmed (the resend path).
    private async Task<int> ApplyWithAPersonsSecretAsync(McpClient client, int releaseId, string secret)
    {
        var asked = await CallAsync(client, McpTools.PlanDeploy, Deploy(releaseId, new JsonObject { ["Region"] = "eu" }, new JsonObject { ["Db.Password"] = new JsonObject { ["$secret"] = "new", ["label"] = "Database password" } }));
        var slotId = Structured(asked)["data"]!["secretsNeeded"]![0]!["slotId"]!.GetValue<string>();
        var filled = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"/api/v2/secret-slots/{slotId}/value", new { value = secret });

        filled.Status.ShouldBe(HttpStatusCode.OK, filled.Raw);

        var plan = await CallAsync(client, McpTools.PreviewPlan, (JsonObject)Structured(asked)[McpToolResults.PreviewAgainWithProperty]!.DeepClone());

        Codes(plan).ShouldBeEmpty(Text(plan));

        var applyWith = (JsonObject)Structured(plan)["applyWith"]!.DeepClone();
        var unconfirmed = await CallAsync(client, McpTools.ApplyPlan, applyWith, expectError: true);

        applyWith["confirmedPlanId"] = Structured(unconfirmed)["data"]!["planId"]!.GetValue<string>();

        var applied = await CallAsync(client, McpTools.ApplyPlan, applyWith);

        return Data(applied)["operations"]![0]!["data"]!["taskId"]!.GetValue<int>();
    }

    private JsonObject Deploy(int releaseId, JsonObject formValues, JsonObject sensitiveFormValues)
    {
        var arguments = new JsonObject { ["spaceId"] = 1, ["releaseId"] = releaseId, ["environmentId"] = _world.EnvironmentId };

        if (formValues != null) arguments["formValues"] = formValues;
        if (sensitiveFormValues != null) arguments["sensitiveFormValues"] = sensitiveFormValues;

        return arguments;
    }

    private static List<string> Codes(CallToolResult result) => Data(result)["operations"]![0]!["blockers"]!.AsArray().Select(b => b!["code"]!.GetValue<string>()).ToList();

    private static JsonNode Rich(CallToolResult result) => Data(result)["operations"]![0]!["rich"]!;

    private static List<(int, string)> StepsOf(JsonNode data) => data["steps"]!.AsArray().Select(s => (s!["index"]!.GetValue<int>(), s["status"]!.ToString())).ToList();

    // What an agent does: wait, tell the user, wait again from the cursor it was given, until what it waits for shows.
    private async Task<CallToolResult> WaitUntilAsync(McpClient client, int taskId, Func<CallToolResult, bool> until)
    {
        long? cursor = null;

        for (var i = 0; i < MaxWaits; i++)
        {
            var wait = await CallAsync(client, McpTools.WaitTask, cursor == null ? new JsonObject { ["taskId"] = taskId, ["waitSeconds"] = 2 } : new JsonObject { ["taskId"] = taskId, ["afterSequenceNumber"] = cursor, ["waitSeconds"] = 2 });

            cursor = Data(wait)["nextSequenceNumber"]?.GetValue<long>();

            if (until(wait) && !Data(wait)["hasMoreLines"]!.GetValue<bool>()) return wait;
        }

        throw new InvalidOperationException($"task {taskId} did not reach the awaited state within {MaxWaits} waits; check SELECT state, has_pending_interruptions FROM server_task WHERE id = {taskId}");
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private async Task<McpClient> ConnectAsync(string apiKey)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_fixture.BaseAddress, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = apiKey, ["X-Space-Id"] = "1" } });

        return await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = CurrentProtocol });
    }

    private async Task<CallToolResult> CallAsync(McpClient client, string tool, JsonObject arguments, bool expectError = false)
    {
        var given = JsonSerializer.Deserialize<Dictionary<string, object>>(arguments.ToJsonString());
        var result = await client.CallToolAsync(tool, given);

        _answers.Add(result.StructuredContent?.GetRawText() + Text(result));
        result.IsError.GetValueOrDefault().ShouldBe(expectError, $"{tool}: {Text(result)}");

        return result;
    }

    private static JsonNode Data(CallToolResult result) => Structured(result)["data"]!;

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    // ── Seeding ─────────────────────────────────────────────────────────────

    // Two required prompts (one sensitive), a manual intervention the owner's team answers, then a run-on-server Bash step reading both answers.
    private Task SeedProcessAsync() => _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var builder = new TestDataBuilder(repository, unitOfWork);
        var project = await repository.QueryNoTracking<Project>(p => p.Id == _world.ProjectId).SingleAsync();

        _variableSetId = project.VariableSetId;

        var approve = await builder.CreateDeploymentStepAsync(project.DeploymentProcessId, 1, "Approve");
        var approveAction = await builder.CreateDeploymentActionAsync(approve.Id, 1, "Approve", actionType: SpecialVariables.ActionTypes.Manual);

        await builder.CreateActionPropertiesAsync(approveAction.Id, (SpecialVariables.Action.ManualInstructions, Instructions), (SpecialVariables.Action.ManualResponsibleTeamIds, _team.Id.ToString()));

        var say = await builder.CreateDeploymentStepAsync(project.DeploymentProcessId, 2, "Say");

        await builder.CreateStepPropertiesAsync(say.Id, ("Squid.Action.RunOnServer", "true"));

        var sayAction = await builder.CreateDeploymentActionAsync(say.Id, 1, "Say", actionType: "Squid.Script");

        await builder.CreateActionPropertiesAsync(sayAction.Id, ("Squid.Action.Script.ScriptBody", "echo \"region=#{Region}\"; p='#{Db.Password}'; echo \"password-length=${#p}\""), ("Squid.Action.Script.Syntax", "Bash"));
    });

    private async Task<int> CreateReleaseAsync()
    {
        var release = await _api.PostAsync(_administrator, "/api/v2/releases", new { version = $"1.0.{Random.Shared.Next(1, 1_000_000)}", projectId = _world.ProjectId, channelId = _world.ChannelId });

        return release.Data?["id"]?.GetValue<int>() ?? throw new InvalidOperationException($"release was not created: {release.Raw}");
    }

    // Saved through the variable service as a person's save is: the prompts survive its save and read, so the release's snapshot carries them.
    private Task AddPromptsAsync(int variableSetId) => _fixture.Run<IVariableService>(variables => variables.AddVariablesAsync(variableSetId, [Prompt("Db.Password", "Database password", true), Prompt("Region", "Region", false)], CancellationToken.None));

    private static VariableModel Prompt(string name, string label, bool sensitive) => new() { Name = name, Value = string.Empty, Type = sensitive ? VariableType.Password : VariableType.String, IsSensitive = sensitive, PromptLabel = label, PromptRequired = true };

    // The team RoutingTestUsers made for the owner: the intervention names it as responsible.
    private Task<(int Id, string Name)> NewestRoutingTeamAsync() => _fixture.Run<SquidDbContext, (int Id, string Name)>(async db =>
    {
        var team = await db.Set<Team>().AsNoTracking().Where(t => t.Name.StartsWith("routing-e2e-team-")).OrderByDescending(t => t.Id).FirstAsync();

        return (team.Id, team.Name);
    });

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/users/me/api-keys") { Content = new StringContent(JsonSerializer.Serialize(new { purpose = $"mcp run details e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }), Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, raw);

        return JsonNode.Parse(raw)!["data"]!["apiKey"]!.GetValue<string>();
    }

    private Task<string> LogTextAsync(int taskId) => _fixture.Run<SquidDbContext, string>(async db => string.Join("\n", await db.Set<ServerTaskLog>().AsNoTracking().Where(l => l.ServerTaskId == taskId).Select(l => l.MessageText).ToListAsync()));

    private Task<string> ScalarAsync(string sql) => _fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new Npgsql.NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });
}
