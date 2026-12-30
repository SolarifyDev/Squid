using System.Collections.Concurrent;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Shouldly;
using Squid.Api.Errors;
using Squid.Api.Mcp;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Xunit;
using static Squid.E2ETests.Assistant.AssistantTestSupport;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// High fidelity: one request over REST (v2), the MCP endpoint (official client, real Kestrel) and the in-product assistant's executor, over a real, isolated Postgres database. All three refuse it with
/// the same code, words and kind.
/// </summary>
[Trait("Category", "McpE2E")]
public class SameRefusalEverywhereE2ETests(KestrelApiHostE2EFixture<SameRefusalEverywhereE2ETests> fixture) : IClassFixture<KestrelApiHostE2EFixture<SameRefusalEverywhereE2ETests>>
{
    private const int Nothing = 99_999_999;

    [Theory]
    [InlineData("Environment_GetEnvironment", "environments", "SELECT id FROM environment WHERE space_id = {1}")]
    [InlineData("Channel_GetChannel", "channels", "SELECT id FROM channel WHERE project_id = {0}")]
    [InlineData("LifeCycle_GetLifecycleDetail", "lifecycles", "SELECT lifecycle_id FROM project WHERE id = {0}")]
    [InlineData("ProjectGroup_GetProjectGroup", "project-groups", "SELECT project_group_id FROM project WHERE id = {0}")]
    [InlineData("DeploymentProcess_GetDeploymentProcess", "deployment-processes", "SELECT deployment_process_id FROM project WHERE id = {0}")]
    [InlineData("Release_GetRelease", "releases", "INSERT INTO release (version, project_id, channel_id, space_id, project_variable_set_snapshot_id, project_deployment_process_snapshot_id, created_date, created_by, last_modified_date, last_modified_by) SELECT '1.0.0', {0}, id, {1}, 0, 0, now(), 1, now(), 1 FROM channel WHERE project_id = {0} RETURNING id")]
    public async Task WhatIsNotThere_AndWhatIsOfAnotherSpace_AnswerTheSameOnEverySurface(string operation, string route, string idOfTheirs)
    {
        var otherSpaceId = await SpaceIsolation.CreateSpaceAsync(fixture);
        var theirs = await DeliverySeed.CreateAsync(fixture, $"theirs-{Guid.NewGuid():N}"[..20], otherSpaceId);
        var id = int.Parse(await ScalarAsync(fixture, string.Format(idOfTheirs, theirs.ProjectId, otherSpaceId)));
        var caller = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);

        var missing = await AnswersAsync(caller, operation, route, Nothing);
        var foreign = await AnswersAsync(caller, operation, route, id);

        foreach (var answers in new[] { missing, foreign })
        {
            answers.Rest.Code.ShouldBe(404);
            answers.Mcp.ShouldBe(answers.Rest);
            answers.Assistant.ShouldBe(answers.Rest);
        }
    }

    [Fact]
    public async Task ASpaceTheyAreNotIn_IsRefusedAlike_WhetherItExistsOrNot_OnEverySurface()
    {
        var otherSpaceId = await SpaceIsolation.CreateSpaceAsync(fixture);
        var caller = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);

        foreach (var spaceId in new[] { otherSpaceId, Nothing })
        {
            var rest = await caller.SendAsync(fixture.Client, Credential.ApiKey, HttpMethod.Get, "/api/v2/environments", spaceId: spaceId);
            await using var client = await ConnectAsync(caller);
            var mcp = await client.CallToolAsync(McpTools.ListEnvironments, new Dictionary<string, object> { ["spaceId"] = spaceId });
            var assistant = await ExecutorOf(fixture).ExecuteAsync(Call(UserIdOf(caller), spaceId, McpTools.ListEnvironments), CancellationToken.None);

            int[] codes = [Of(rest.Body).Code, Of(JsonNode.Parse(mcp.StructuredContent!.Value.GetRawText())).Code, Of(StructuredOf(assistant)).Code];
            codes.ShouldBe([403, 403, 403], $"space {spaceId}: {rest.Raw} / {assistant.Text}");
        }
    }

    // The database fails under a plain read. What it says about itself stays in the log; the older routes, whose answers are recorded, are not asked here.
    [Fact]
    public async Task AFaultOfTheDatabase_SaysNothingOfIt_OnEverySurface()
    {
        var caller = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);

        await ScalarAsync(fixture, "ALTER TABLE lifecycle RENAME TO lifecycle_gone; SELECT 1");

        try
        {
            var answers = await AnswersAsync(caller, "LifeCycle_GetLifecycleDetail", "lifecycles", 1);

            foreach (var answer in new[] { answers.Rest, answers.Mcp, answers.Assistant })
            {
                (answer.Code, answer.ErrorKind).ShouldBe((500, null));
                answer.Message.ShouldStartWith(CanonicalErrorRule.UnexpectedError);
                answer.Message.ShouldNotContain("lifecycle");
            }

            await ShouldBeInTheLogUnderItsIdAsync(caller);
        }
        finally
        {
            await ScalarAsync(fixture, "ALTER TABLE lifecycle_gone RENAME TO lifecycle; SELECT 1");
        }
    }

    // An AI agent changes something through a plan, whose answer reports the failure of an operation inside it: the words are those REST answers with.
    [Theory]
    [InlineData("TargetTag_CreateTargetTag", "target-tags")]
    [InlineData("Team_Create", "teams")]
    public async Task ANameThatIsTaken_IsToldAsThat_AndNamesNoIndex_OverRestAndMcp(string operation, string route)
    {
        var caller = await IdentityTestUsers.CreateAdministratorAsync(fixture, $"admin-{Guid.NewGuid():N}");
        var body = new { name = $"taken-{Guid.NewGuid():N}", spaceId = 1 };

        ((int)(await caller.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/{route}", body)).Status).ShouldBeInRange(200, 201);

        var rest = Of((await caller.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/{route}", body)).Body);
        var failed = await ApplyOverMcpAsync(caller, operation, body);

        rest.Code.ShouldBe(500);

        foreach (var said in new[] { rest.Message, failed })
        {
            said.ShouldStartWith("Something with the same name or key already exists. Squid's log says more");
            said.ShouldNotContain("ix_");
            said.ShouldNotContain("_key");
        }
    }

    [Fact]
    public async Task AnArgumentOfTheWrongType_OverMcp_IsStillNamed()
    {
        var caller = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);
        await using var client = await ConnectAsync(caller);

        var answer = Of(JsonNode.Parse((await client.CallToolAsync(McpTools.ListReleases, new Dictionary<string, object> { ["projectId"] = "not a number" })).StructuredContent!.Value.GetRawText()));

        answer.Code.ShouldBe(400);
        answer.Message.ShouldContain("projectId");
    }

    private async Task<string> ApplyOverMcpAsync(RoutingCaller caller, string operation, object body)
    {
        await using var client = await ConnectAsync(caller);

        var plan = await StructuredAsync(client, McpTools.PreviewPlan, new { operations = new[] { new { @ref = "a", operationId = operation, body } }, spaceId = 1 });
        var apply = (JsonObject)(plan["applyWith"] ?? throw new ShouldAssertException(plan.ToJsonString())).DeepClone();
        var applied = await StructuredAsync(client, McpTools.ApplyPlan, apply);

        if (applied["errorKind"]?.GetValue<string>() == "ConfirmationRequired")
        {
            apply["confirmedPlanId"] = applied["data"]!["planId"]!.GetValue<string>();
            applied = await StructuredAsync(client, McpTools.ApplyPlan, apply);
        }

        return (applied["data"]?["operations"]?[0]?["errors"]?[0]?["message"] ?? throw new ShouldAssertException(applied.ToJsonString())).GetValue<string>();
    }

    private static async Task<JsonNode> StructuredAsync(McpClient client, string tool, object arguments) => JsonNode.Parse((await client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(arguments)))).StructuredContent!.Value.GetRawText());

    // Whoever reads the answer finds the line of the log by the id in it, and there is everything the answer does not say.
    private async Task ShouldBeInTheLogUnderItsIdAsync(RoutingCaller caller)
    {
        var events = new ConcurrentQueue<LogEvent>();
        var original = Log.Logger;
        await using var logger = Squid.Api.Program.BaseLoggerConfiguration("Squid.Api").WriteTo.Sink(new EventSink(events)).CreateLogger();

        try
        {
            Log.Logger = logger;

            var answer = await caller.SendAsync(fixture.Client, Credential.ApiKey, HttpMethod.Get, "/api/v2/lifecycles/1");
            var id = answer.Header("X-Correlation-ID");
            var line = events.Single(e => e.Level == LogEventLevel.Error && e.MessageTemplate.Text.StartsWith("Unhandled exception") && e.Exception?.ToString().Contains("relation \"lifecycle\" does not exist") == true);

            id.ShouldNotBeNullOrEmpty();
            Of(answer.Body).Message.ShouldBe($"{CanonicalErrorRule.UnexpectedError} Its log says more, under the correlation id {id}.");
            line.Properties["CorrelationId"].ToString().ShouldBe($"\"{id}\"");
        }
        finally
        {
            Log.Logger = original;
        }
    }

    private sealed class EventSink(ConcurrentQueue<LogEvent> events) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => events.Enqueue(logEvent);
    }

    private async Task<Answers> AnswersAsync(RoutingCaller caller, string operation, string route, int id)
    {
        var rest = await caller.SendAsync(fixture.Client, Credential.ApiKey, HttpMethod.Get, $"/api/v2/{route}/{id}");
        var arguments = new { operationId = operation, routeValues = new Dictionary<string, int> { ["id"] = id } };
        await using var client = await ConnectAsync(caller);
        var mcp = await client.CallToolAsync(McpTools.CallRead, JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(arguments)));
        var assistant = await ExecutorOf(fixture).ExecuteAsync(Call(UserIdOf(caller), 1, McpTools.CallRead, arguments), CancellationToken.None);

        return new Answers(Of(rest.Body), Of(JsonNode.Parse(mcp.StructuredContent!.Value.GetRawText())), Of(StructuredOf(assistant)));
    }

    private async Task<McpClient> ConnectAsync(RoutingCaller caller)
    {
        var headers = new Dictionary<string, string> { ["X-API-KEY"] = caller.ApiKey, ["X-Space-Id"] = "1" };

        return await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(fixture.BaseAddress, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = headers }));
    }

    private static Answer Of(JsonNode answer) => new(answer!["code"]!.GetValue<int>(), answer["msg"]?.GetValue<string>(), answer["errorKind"]?.GetValue<string>());

    private sealed record Answer(int Code, string Message, string ErrorKind);

    private sealed record Answers(Answer Rest, Answer Mcp, Answer Assistant);
}
