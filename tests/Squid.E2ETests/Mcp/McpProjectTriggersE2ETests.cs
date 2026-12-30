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
using Squid.Core.Services.Plans.Exceptions;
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
        catalog["totalCount"]!.GetValue<int>().ShouldBe(6);

        var scheduled = Data(await CallAsync(client, McpTools.DescribeProjectTriggerType, new { triggerType = ProjectTriggerTypes.Scheduled, actionType = ProjectTriggerActions.DeployNewRelease }));
        scheduled["fields"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()).ShouldContain("schedule.expression");
        scheduled["examples"]!.AsArray().Count.ShouldBeGreaterThanOrEqualTo(3);

        var autoDeploy = Data(await CallAsync(client, McpTools.DescribeProjectTriggerType, new { triggerType = ProjectTriggerTypes.DeploymentTarget, actionType = ProjectTriggerActions.AutoDeploy }));
        autoDeploy["constraints"]!.AsArray().Select(c => c!.GetValue<string>()).ShouldContain(c => c.Contains("untenanted"));

        var externalFeed = Data(await CallAsync(client, McpTools.DescribeProjectTriggerType, new { triggerType = ProjectTriggerTypes.ExternalFeed, actionType = ProjectTriggerActions.CreateRelease }));
        externalFeed["fields"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()).ShouldContain("sources");

        var gitRepo = Data(await CallAsync(client, McpTools.DescribeProjectTriggerType, new { triggerType = ProjectTriggerTypes.GitRepository, actionType = ProjectTriggerActions.CreateRelease }));
        gitRepo["fields"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()).ShouldContain("repositories");

        var unknown = Error(await CallAsync(client, McpTools.DescribeProjectTriggerType, new { triggerType = "Scheduled", actionType = "Nope" }, expectError: true));
        unknown["code"]!.GetValue<int>().ShouldBe(404);

        var op = Data(await CallAsync(client, McpTools.DescribeOperation, new { operationId = "ProjectTrigger_CreateProjectTrigger" }));
        op["see"]!.GetValue<string>().ShouldContain(McpTools.DescribeProjectTriggerType);

        // REST catalog endpoints: list, filter, describe, 404, invalid paging
        var restList = await SendRestAsync(HttpMethod.Get, "/api/v2/project-trigger-types?triggerType=Scheduled");
        restList.Status.ShouldBe(HttpStatusCode.OK, restList.Raw);
        restList.Body!["data"]!["totalCount"]!.GetValue<int>().ShouldBe(3);

        var restGet = await SendRestAsync(HttpMethod.Get, "/api/v2/project-trigger-types/DeploymentTarget/AutoDeploy");
        restGet.Status.ShouldBe(HttpStatusCode.OK, restGet.Raw);
        restGet.Body!["data"]!["requiredPermissions"]!.AsArray().Select(p => p!.GetValue<string>()).ShouldContain("ProjectView");

        var restMissing = await SendRestAsync(HttpMethod.Get, "/api/v2/project-trigger-types/Scheduled/Nope");
        restMissing.Status.ShouldBe(HttpStatusCode.NotFound, restMissing.Raw);

        var restBadPaging = await SendRestAsync(HttpMethod.Get, "/api/v2/project-trigger-types?take=0");
        restBadPaging.Status.ShouldBe(HttpStatusCode.BadRequest, restBadPaging.Raw);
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
        var createDetails = createOp["details"]!.AsArray().Select(d => d!.GetValue<string>()).ToList();
        createDetails.ShouldContain(d => d.Contains("Nightly release"));
        createDetails.ShouldContain(d => d.Contains("next run:"));

        var appliedCreate = await ConfirmAndApplyAsync(client, createScheduled);
        appliedCreate["status"]!.GetValue<string>().ShouldBe("Applied");
        var triggerId = appliedCreate["operations"]![0]!["data"]!["id"]!.GetValue<int>();

        // 2. Preview AND apply updating it -> verify Diff.Available == true and revision advances to 2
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

        var appliedUpdate = await ConfirmAndApplyAsync(client, updatePlan);
        appliedUpdate["status"]!.GetValue<string>().ShouldBe("Applied");
        appliedUpdate["operations"]![0]!["data"]!["revision"]!.GetValue<int>().ShouldBe(2);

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

        // 4. Disable -> Enable -> Delete full lifecycle + Drift detection
        var disablePlan = await PreviewAsync(client, McpTools.PreviewPlan, new
        {
            operations = new[]
            {
                new
                {
                    @ref = "dis",
                    operationId = "ProjectTrigger_DisableProjectTrigger",
                    routeValues = new { id = triggerId },
                    body = new { projectId = _world.ProjectId, expectedRevision = 2 }
                }
            }
        });
        var secondDisablePlan = await PreviewAsync(client, McpTools.PreviewPlan, new
        {
            operations = new[]
            {
                new
                {
                    @ref = "dis2",
                    operationId = "ProjectTrigger_DisableProjectTrigger",
                    routeValues = new { id = triggerId },
                    body = new { projectId = _world.ProjectId, expectedRevision = 2 }
                }
            }
        });

        var appliedDisable = await ConfirmAndApplyAsync(client, disablePlan);
        appliedDisable["status"]!.GetValue<string>().ShouldBe("Applied");
        appliedDisable["operations"]![0]!["data"]!["isDisabled"]!.GetValue<bool>().ShouldBeTrue();

        // Applying the earlier plan after the trigger revision changed must fail as drifted
        var drifted = Error(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(secondDisablePlan), expectError: true));
        drifted["errorKind"]!.GetValue<string>().ShouldBe(PlanDriftedException.ErrorKind);

        var enablePlan = await PreviewAsync(client, McpTools.PreviewPlan, new
        {
            operations = new[]
            {
                new
                {
                    @ref = "en",
                    operationId = "ProjectTrigger_EnableProjectTrigger",
                    routeValues = new { id = triggerId },
                    body = new { projectId = _world.ProjectId, expectedRevision = 3 }
                }
            }
        });
        var appliedEnable = await ConfirmAndApplyAsync(client, enablePlan);
        appliedEnable["status"]!.GetValue<string>().ShouldBe("Applied");
        appliedEnable["operations"]![0]!["data"]!["isDisabled"]!.GetValue<bool>().ShouldBeFalse();

        var deletePlan = await PreviewAsync(client, McpTools.PreviewPlan, new
        {
            operations = new[]
            {
                new
                {
                    @ref = "del",
                    operationId = "ProjectTrigger_DeleteProjectTrigger",
                    routeValues = new { id = triggerId },
                    body = new { projectId = _world.ProjectId, expectedRevision = 4 }
                }
            }
        });
        Data(deletePlan.Result)["operations"]![0]!["diff"]!["available"]!.GetValue<bool>().ShouldBeTrue();
        var appliedDelete = await ConfirmAndApplyAsync(client, deletePlan);
        appliedDelete["status"]!.GetValue<string>().ShouldBe("Applied");
        appliedDelete["operations"]![0]!["data"]!["isDeleted"]!.GetValue<bool>().ShouldBeTrue();

        // 5. Invalid config blocks preview with ValidationFailed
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

        // 6. Auto-deploy trigger touching protected environment reports riskReason and applies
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
        var appliedAuto = await ConfirmAndApplyAsync(client, autoPlan);
        appliedAuto["status"]!.GetValue<string>().ShouldBe("Applied");
    }

    [Fact]
    public async Task AnAgent_CanChainTriggerCreation_WithDeferredReferencesToProjectAndEnvironment()
    {
        await using var client = await ConnectAsync(_agentKey);

        var (groupId, lifecycleId) = await _fixture.Run<SquidDbContext, (int GroupId, int LifecycleId)>(async db =>
        {
            var project = await db.Set<Squid.Core.Persistence.Entities.Deployments.Project>().SingleAsync(p => p.Id == _world.ProjectId);
            return (project.ProjectGroupId, project.LifecycleId);
        });

        // 1. Chain CreateProject -> CreateProjectTrigger (projectId is $ref)
        var projectTriggerPlan = await PreviewAsync(client, McpTools.PreviewPlan, new
        {
            operations = new object[]
            {
                new
                {
                    @ref = "proj",
                    operationId = "Project_CreateProject",
                    body = new
                    {
                        project = new
                        {
                            name = $"Ref Project {Guid.NewGuid():N}",
                            projectGroupId = groupId,
                            lifecycleId
                        }
                    }
                },
                new
                {
                    @ref = "trig",
                    operationId = "ProjectTrigger_CreateProjectTrigger",
                    body = new
                    {
                        projectId = new Dictionary<string, string> { ["$ref"] = "proj", ["path"] = "/id" },
                        name = "Auto-deploy on new project",
                        triggerType = ProjectTriggerTypes.DeploymentTarget,
                        actionType = ProjectTriggerActions.AutoDeploy,
                        configuration = new { schemaVersion = 1, environmentIds = new[] { _world.EnvironmentId } }
                    }
                }
            }
        });

        var projTriggerPreview = Data(projectTriggerPlan.Result)["operations"]![1]!;
        projTriggerPreview["outcome"]!.GetValue<string>().ShouldBe("Deferred");
        var appliedProjectPlan = await ConfirmAndApplyAsync(client, projectTriggerPlan);
        appliedProjectPlan["status"]!.GetValue<string>().ShouldBe("Applied");
        appliedProjectPlan["operations"]![1]!["data"]!["id"]!.GetValue<int>().ShouldBeGreaterThan(0);

        // 2. Chain CreateEnvironment -> CreateProjectTrigger (configuration.destinationEnvironmentId is $ref)
        var envSlug = $"ref-env-{Guid.NewGuid():N}";
        var envTriggerPlan = await PreviewAsync(client, McpTools.PreviewPlan, new
        {
            operations = new object[]
            {
                new
                {
                    @ref = "env",
                    operationId = "Environment_CreateEnvironment",
                    body = new { name = envSlug, slug = envSlug }
                },
                new
                {
                    @ref = "sched",
                    operationId = "ProjectTrigger_CreateProjectTrigger",
                    body = new
                    {
                        projectId = _world.ProjectId,
                        name = "Scheduled for new env",
                        triggerType = ProjectTriggerTypes.Scheduled,
                        actionType = ProjectTriggerActions.DeployNewRelease,
                        configuration = new
                        {
                            schemaVersion = 1,
                            channelId = _world.ChannelId,
                            destinationEnvironmentId = new Dictionary<string, string> { ["$ref"] = "env", ["path"] = "/environment/id" },
                            timeZoneId = "UTC",
                            schedule = new { type = "CronExpression", expression = "0 0 4 * * *" }
                        }
                    }
                }
            }
        });

        var envTriggerPreview = Data(envTriggerPlan.Result)["operations"]![1]!;
        envTriggerPreview["outcome"]!.GetValue<string>().ShouldBe("Deferred");
        var appliedEnvPlan = await ConfirmAndApplyAsync(client, envTriggerPlan);
        appliedEnvPlan["status"]!.GetValue<string>().ShouldBe("Applied", appliedEnvPlan.ToJsonString());
        appliedEnvPlan["operations"]![1]!["data"]!["id"]!.GetValue<int>().ShouldBeGreaterThan(0);
    }

    private static async Task<JsonNode> ConfirmAndApplyAsync(McpClient client, Preview plan)
    {
        var confirmation = Error(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true));
        confirmation["errorKind"]!.GetValue<string>().ShouldBe(PlanConfirmationRequiredException.ErrorKind);
        var planId = confirmation["data"]!["planId"]!.GetValue<string>();

        return Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan, planId)));
    }

    private async Task<(HttpStatusCode Status, JsonNode Body, string Raw)> SendRestAsync(HttpMethod method, string path)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _owner.Jwt);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return (response.StatusCode, string.IsNullOrWhiteSpace(raw) ? null : JsonNode.Parse(raw), raw);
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
