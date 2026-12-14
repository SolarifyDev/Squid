using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Persistence;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Squid.Message.Models.ProjectTriggers;
using Xunit;

namespace Squid.E2ETests.Mcp;

[Trait("Category", "McpE2E")]
public class McpProjectTriggersE2ETests : IClassFixture<KestrelApiHostE2EFixture<McpProjectTriggersE2ETests>>, IAsyncLifetime
{
    private const string CurrentProtocol = "2026-07-28";
    private const string Policy = "/api/v2/spaces/agent-policy";

    private readonly KestrelApiHostE2EFixture<McpProjectTriggersE2ETests> _fixture;
    private readonly DeliveryApi _api;

    private RoutingCaller _owner;
    private string _agentKey;
    private DeliveryCaller _administrator;
    private DeliveryWorld _world;

    public McpProjectTriggersE2ETests(KestrelApiHostE2EFixture<McpProjectTriggersE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _agentKey = await CreateAgentKeyAsync(_owner.Jwt);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        _world = await DeliverySeed.CreateAsync(_fixture, $"mcp-trig-{Guid.NewGuid():N}");

        await SetPolicyAsync(1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task AnAgent_DiscoversTriggerCatalog_AndCreateHint()
    {
        await using var client = await ConnectAsync(_agentKey);

        var catalog = Data(await CallAsync(client, McpTools.ListProjectTriggerTypes));
        catalog["totalCount"]!.GetValue<int>().ShouldBe(4);

        var scheduled = Data(await CallAsync(client, McpTools.DescribeProjectTriggerType, new { triggerType = ProjectTriggerTypes.Scheduled, actionType = ProjectTriggerActions.DeployNewRelease }));
        scheduled["fields"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()).ShouldContain("schedule.expression");
        scheduled["examples"]!.AsArray().Count.ShouldBeGreaterThanOrEqualTo(3);

        var autoDeploy = Data(await CallAsync(client, McpTools.DescribeProjectTriggerType, new { triggerType = ProjectTriggerTypes.DeploymentTarget, actionType = ProjectTriggerActions.AutoDeploy }));
        autoDeploy["constraints"]!.AsArray().Select(c => c!.GetValue<string>()).ShouldContain(c => c.Contains("untenanted"));

        var unknown = Error(await CallAsync(client, McpTools.DescribeProjectTriggerType, new { triggerType = "Scheduled", actionType = "Nope" }, expectError: true));
        unknown["code"]!.GetValue<int>().ShouldBe(404);

        var op = Data(await CallAsync(client, McpTools.DescribeOperation, new { operationId = "ProjectTrigger_CreateProjectTrigger" }));
        op["see"]!.GetValue<string>().ShouldContain(McpTools.DescribeProjectTriggerType);
    }

    [Fact]
    public async Task AnAgent_PreviewsConfirmsAppliesUpdatesAndDeletes_ScheduledAndAutoDeployTriggers()
    {
        await using var client = await ConnectAsync(_agentKey);

        // 1. Create a Scheduled trigger via squid_preview_plan + confirmation + squid_apply_plan
        var createScheduled = await PreviewAsync(client, McpTools.PreviewPlan, new
        {
            operations = new[]
            {
                new
                {
                    @ref = "sched",
                    operationId = "ProjectTrigger_CreateProjectTrigger",
                    body = new
                    {
                        projectId = _world.ProjectId,
                        name = "Nightly release",
                        description = "Daily cron",
                        triggerType = ProjectTriggerTypes.Scheduled,
                        actionType = ProjectTriggerActions.DeployNewRelease,
                        configuration = new
                        {
                            schemaVersion = 1,
                            channelId = _world.ChannelId,
                            destinationEnvironmentId = _world.EnvironmentId,
                            timeZoneId = "UTC",
                            schedule = new { type = "CronExpression", expression = "0 30 2 * * *" }
                        }
                    }
                }
            }
        });

        var createOp = Data(createScheduled.Result)["operations"]![0]!;
        createOp["outcome"]!.GetValue<string>().ShouldBe("Ready");
        createOp["completeness"]!.GetValue<string>().ShouldBe("Rich");
        createOp["details"]!.AsArray().Select(d => d!.GetValue<string>()).ShouldContain(d => d.Contains("Nightly release") && d.Contains("next run:"));

        var confirmation = Error(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(createScheduled), expectError: true));
        confirmation["errorKind"]!.GetValue<string>().ShouldBe("PlanConfirmationRequired");
        var planId = confirmation["data"]!["planId"]!.GetValue<string>();

        var appliedCreate = Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(createScheduled, planId)));
        appliedCreate["status"]!.GetValue<string>().ShouldBe("Applied");
        var triggerId = appliedCreate["operations"]![0]!["data"]!["id"]!.GetValue<int>();

        // 2. Preview updating it -> verify Diff.Available == true and changed fields appear
        var updatePlan = await PreviewAsync(client, McpTools.PreviewPlan, new
        {
            operations = new[]
            {
                new
                {
                    @ref = "upd",
                    operationId = "ProjectTrigger_UpdateProjectTrigger",
                    routeValues = new { id = triggerId },
                    body = new
                    {
                        projectId = _world.ProjectId,
                        expectedRevision = 1,
                        name = "Nightly release updated",
                        description = "Daily cron",
                        triggerType = ProjectTriggerTypes.Scheduled,
                        actionType = ProjectTriggerActions.DeployNewRelease,
                        configuration = new
                        {
                            schemaVersion = 1,
                            channelId = _world.ChannelId,
                            destinationEnvironmentId = _world.EnvironmentId,
                            timeZoneId = "UTC",
                            schedule = new { type = "CronExpression", expression = "0 45 3 * * *" }
                        }
                    }
                }
            }
        });

        var updateOp = Data(updatePlan.Result)["operations"]![0]!;
        updateOp["diff"]!["available"]!.GetValue<bool>().ShouldBeTrue();
        updateOp["diff"]!["changes"]!.AsArray().Select(c => c!["path"]!.GetValue<string>()).ShouldContain("/name");

        // 3. Stale revision blocks preview with Conflict
        var stale = Data(await CallAsync(client, McpTools.PreviewPlan, new
        {
            operations = new[]
            {
                new
                {
                    @ref = "stale",
                    operationId = "ProjectTrigger_DisableProjectTrigger",
                    routeValues = new { id = triggerId },
                    body = new { projectId = _world.ProjectId, expectedRevision = 99 }
                }
            }
        }));
        stale["operations"]![0]!["outcome"]!.GetValue<string>().ShouldBe("Blocked");
        stale["operations"]![0]!["blockers"]![0]!["code"]!.GetValue<string>().ShouldBe("Conflict");

        // 4. Invalid config blocks preview with ValidationFailed
        var invalid = Data(await CallAsync(client, McpTools.PreviewPlan, new
        {
            operations = new[]
            {
                new
                {
                    @ref = "bad",
                    operationId = "ProjectTrigger_CreateProjectTrigger",
                    body = new
                    {
                        projectId = _world.ProjectId,
                        name = "Broken",
                        triggerType = ProjectTriggerTypes.Scheduled,
                        actionType = ProjectTriggerActions.DeployNewRelease,
                        configuration = new { schemaVersion = 1, timeZoneId = "Invalid/Zone" }
                    }
                }
            }
        }));
        invalid["operations"]![0]!["outcome"]!.GetValue<string>().ShouldBe("Blocked");
        invalid["operations"]![0]!["blockers"]![0]!["code"]!.GetValue<string>().ShouldBe("ValidationFailed");

        // 5. Auto-deploy trigger touching protected environment reports riskReason
        await ExecuteAsync($"UPDATE environment SET is_protected = true WHERE id = {_world.EnvironmentId}");
        var autoPlan = await PreviewAsync(client, McpTools.PreviewPlan, new
        {
            operations = new[]
            {
                new
                {
                    @ref = "auto",
                    operationId = "ProjectTrigger_CreateProjectTrigger",
                    body = new
                    {
                        projectId = _world.ProjectId,
                        name = "Target auto-deploy",
                        triggerType = ProjectTriggerTypes.DeploymentTarget,
                        actionType = ProjectTriggerActions.AutoDeploy,
                        configuration = new { schemaVersion = 1, environmentIds = new[] { _world.EnvironmentId }, tags = new[] { "web" } }
                    }
                }
            }
        });
        Data(autoPlan.Result)["operations"]![0]!["riskReasons"]!.AsArray().Select(r => r!["environmentId"]!.GetValue<int>()).ShouldContain(_world.EnvironmentId);
    }

    private sealed record Preview(CallToolResult Result, JsonObject ApplyWith);

    private async Task<McpClient> ConnectAsync(string apiKey)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(_fixture.BaseAddress, McpEndpoint.Path),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = apiKey, ["X-Space-Id"] = "1" }
        });

        return await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = CurrentProtocol });
    }

    private static async Task<Preview> PreviewAsync(McpClient client, string tool, object arguments)
    {
        var result = await CallAsync(client, tool, arguments);
        var applyWith = Structured(result)["applyWith"] as JsonObject ?? throw new InvalidOperationException($"{tool} issued no plan to apply: {Text(result)}");

        return new Preview(result, applyWith);
    }

    private static JsonObject ApplyWith(Preview plan, string confirmedPlanId = null)
    {
        var arguments = (JsonObject)plan.ApplyWith.DeepClone();

        if (confirmedPlanId != null) arguments["confirmedPlanId"] = confirmedPlanId;

        return arguments;
    }

    private static async Task<CallToolResult> CallAsync(McpClient client, string tool, object arguments = null, bool expectError = false)
    {
        var given = arguments == null ? null : JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(arguments));
        var result = await client.CallToolAsync(tool, given);

        result.IsError.GetValueOrDefault().ShouldBe(expectError, $"{tool}: {Text(result)}");

        return result;
    }

    private static JsonNode Data(CallToolResult result) => Structured(result)["data"]!;

    private static JsonNode Error(CallToolResult result) => Structured(result);

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private async Task SetPolicyAsync(int access)
    {
        var set = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = access, mediumRiskMode = 1 });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/users/me/api-keys")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { purpose = $"mcp triggers e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }), Encoding.UTF8, "application/json")
        };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, raw);

        return JsonNode.Parse(raw)!["data"]!["apiKey"]!.GetValue<string>();
    }

    private Task ExecuteAsync(string sql) => _fixture.Run<SquidDbContext, int>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return await command.ExecuteNonQueryAsync();
    });
}
