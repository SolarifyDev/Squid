using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;
using Shouldly;
using Squid.Api.Mcp;
using ModelContextProtocol;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.Plans;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Plans;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// High fidelity: the plan tools of the built-in MCP endpoint driven by the official ModelContextProtocol C# client (Streamable HTTP, protocol
/// 2026-07-28) against the production API host on real Kestrel bound to a free loopback port, over a real, isolated Postgres database: the tool
/// invoker, the plan service (token, drift check, idempotency, confirmation, the AI-agent gate) and the whole Mediator pipe. Low (create a
/// project) and Medium (create a release) plans apply on the first call; a High plan (deploy) needs a person's confirmation, by resend or by
/// MRTR elicitation (accept, decline), and an answer counts only with the server's own request state; a resource changed since the preview is
/// drift; a retried apply replays; a ReadOnly or Disabled space and a protected environment are honoured. Each check reads the database.
/// </summary>
[Trait("Category", "McpE2E")]
public class McpPlanToolsE2ETests : IClassFixture<KestrelApiHostE2EFixture<McpPlanToolsE2ETests>>, IAsyncLifetime
{
    private const string CurrentProtocol = "2026-07-28";
    private const string Policy = "/api/v2/spaces/agent-policy";
    private const int PlanAppliedCategory = 25;

    private readonly KestrelApiHostE2EFixture<McpPlanToolsE2ETests> _fixture;
    private readonly DeliveryApi _api;

    private RoutingCaller _owner;
    private string _agentKey;
    private DeliveryCaller _administrator;
    private DeliveryWorld _world;
    private string _worldName;

    public McpPlanToolsE2ETests(KestrelApiHostE2EFixture<McpPlanToolsE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _agentKey = await CreateAgentKeyAsync(_owner.Jwt);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        _worldName = $"mcp-plan-{Guid.NewGuid():N}";
        _world = await DeliverySeed.CreateAsync(_fixture, _worldName);

        await SetPolicyAsync(1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── Low and Medium ──────────────────────────────────────────────────────

    [Fact]
    public async Task ALowPlan_CreateProject_AppliesOnTheFirstCall_AsAnMcpCall_EvenWithAUserKey()
    {
        await using var client = await ConnectAsync(_owner.ApiKey);
        var name = $"mcp-project-{Guid.NewGuid():N}";

        var plan = await PreviewAsync(client, McpTools.PlanCreateProject, await ProjectArgumentsAsync(name));
        var applied = Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan)));

        Data(plan.Result)["risk"]!.GetValue<string>().ShouldBe("Low");
        Data(plan.Result)["requiresConfirmation"]!.GetValue<bool>().ShouldBeFalse();
        applied["status"]!.GetValue<string>().ShouldBe("Applied", applied.ToJsonString());
        (await ScalarAsync($"SELECT count(*)::text FROM project WHERE name = '{name}'")).ShouldBe("1");
        (await ScalarAsync($"SELECT origin::text || ':' || (references_json->>'Origin') FROM event WHERE category = {PlanAppliedCategory} AND references_json->>'PlanId' = '{applied["planId"]!.GetValue<string>()}'")).ShouldBe("2:Mcp");
    }

    [Fact]
    public async Task AMediumPlan_CreateRelease_AppliesOnTheFirstCall()
    {
        await using var client = await ConnectAsync(_agentKey);
        var version = $"2.0.{Random.Shared.Next(1, 1_000_000)}";

        var plan = await PreviewAsync(client, McpTools.PlanCreateRelease, new { projectId = _world.ProjectId, channelId = _world.ChannelId, version });
        var applied = Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan)));

        Data(plan.Result)["risk"]!.GetValue<string>().ShouldBe("Medium");
        applied["status"]!.GetValue<string>().ShouldBe("Applied", applied.ToJsonString());
        (await ScalarAsync($"SELECT count(*)::text FROM release WHERE project_id = {_world.ProjectId} AND version = '{version}'")).ShouldBe("1");
    }

    // A model that retries the same apply (the same arguments, so the same key derived from the token) gets the first result again.
    [Fact]
    public async Task ARetriedApply_WithTheSameArguments_ReplaysIt_AndRunsOnce()
    {
        await using var client = await ConnectAsync(_agentKey);
        var name = $"mcp-retry-{Guid.NewGuid():N}";
        var plan = await PreviewAsync(client, McpTools.PlanCreateProject, await ProjectArgumentsAsync(name));

        var first = Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan)));
        var again = Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan)));

        JsonNode.DeepEquals(again, first).ShouldBeTrue(again.ToJsonString());
        (await ScalarAsync($"SELECT count(*)::text FROM project WHERE name = '{name}'")).ShouldBe("1");
        (await ScalarAsync($"SELECT count(*)::text FROM idempotency_record WHERE idempotency_key = '{McpIdempotencyKeys.DefaultFor(plan.Token)}'")).ShouldBe("1");
    }

    // An agent writes camelCase JSON: a blocker names its field as the JSON pointer into what it sent, next to the C# path REST answers.
    [Fact]
    public async Task AnInvalidStep_PreviewedOverMcp_IsBlocked_WithTheJsonPointerOfEachField()
    {
        await using var client = await ConnectAsync(_agentKey);
        var processId = int.Parse(await ScalarAsync($"SELECT deployment_process_id::text FROM project WHERE id = {_world.ProjectId}"));
        var step = new { name = $"mcp-step-{Guid.NewGuid():N}", actions = new[] { new { actionType = "Squid.Script", properties = new[] { new { propertyName = "Squid.Action.Script.ScriptBody", propertyValue = "echo hi" }, new { propertyName = "Squid.Action.TargetRoles", propertyValue = "web" } } } } };

        var result = await CallAsync(client, McpTools.PreviewPlan, new { operations = new[] { new { @ref = "step", operationId = "DeploymentStep_CreateDeploymentStep", routeValues = new { processId }, body = new { step } } }, spaceId = 1 });
        var blocker = Data(result)["operations"]![0]!["blockers"]!.AsArray().ShouldHaveSingleItem()!;

        blocker["code"]!.GetValue<string>().ShouldBe(PlanIssueCodes.ValidationFailed, Text(result));
        blocker["field"]!.GetValue<string>().ShouldBe("Step.Actions[0].Properties[1].PropertyName");
        blocker["path"]!.GetValue<string>().ShouldBe("/step/actions/0/properties/1/propertyName");
        blocker["message"]!.GetValue<string>().ShouldBe("Squid.Action.TargetRoles is a step property: put it in the step's properties, not the action's.");
        Structured(result)["nextStep"]!.GetValue<string>().ShouldContain($"{PlanIssueCodes.ValidationFailed}: Fix the named field");
    }

    // A containers step whose JSON has the wrong shape is blocked at preview, naming where inside the value, not failed (or emptied) at deploy.
    [Fact]
    public async Task AMalformedContainersValue_PreviewedOverMcp_IsBlocked_NamingThePointerIntoTheValue()
    {
        await using var client = await ConnectAsync(_agentKey);
        var processId = int.Parse(await ScalarAsync($"SELECT deployment_process_id::text FROM project WHERE id = {_world.ProjectId}"));
        var containers = "[{\"Name\":\"web\",\"Image\":\"nginx:1.27\",\"Ports\":[{\"key\":\"http\",\"value\":80}]}]";
        var step = new { name = $"mcp-k8s-{Guid.NewGuid():N}", actions = new[] { new { actionType = "Squid.KubernetesDeployContainers", properties = new[] { new { propertyName = "Squid.Action.KubernetesContainers.Containers", propertyValue = containers } } } } };

        var result = await CallAsync(client, McpTools.PreviewPlan, new { operations = new[] { new { @ref = "step", operationId = "DeploymentStep_CreateDeploymentStep", routeValues = new { processId }, body = new { step } } }, spaceId = 1 });
        var blocker = Data(result)["operations"]![0]!["blockers"]!.AsArray().ShouldHaveSingleItem()!;

        blocker["code"]!.GetValue<string>().ShouldBe(PlanIssueCodes.ValidationFailed, Text(result));
        blocker["field"]!.GetValue<string>().ShouldBe("Step.Actions[0].Properties[0].PropertyValue");
        blocker["path"]!.GetValue<string>().ShouldBe("/step/actions/0/properties/0/propertyValue");
        blocker["message"]!.GetValue<string>().ShouldBe("Squid.Action.KubernetesContainers.Containers at /0/Ports/0/value: expected a string, not an integer.");
    }

    // ── High: confirmation ──────────────────────────────────────────────────

    [Fact]
    public async Task AHighPlan_Deploy_WithoutElicitation_IsConfirmationRequired_ThenAResendWithConfirmedPlanIdApplies()
    {
        await using var client = await ConnectAsync(_agentKey);
        var releaseId = await CreateReleaseAsync(_world);

        var plan = await PreviewAsync(client, McpTools.PlanDeploy, new { releaseId, environmentId = _world.EnvironmentId });
        var unconfirmed = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true);
        var planId = Structured(unconfirmed)["data"]!["planId"]!.GetValue<string>();

        Data(plan.Result)["requiresConfirmation"]!.GetValue<bool>().ShouldBeTrue();
        Structured(unconfirmed)["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        Structured(unconfirmed)["nextStep"]!.GetValue<string>().ShouldContain($"confirmedPlanId \"{planId}\"");
        Text(unconfirmed).ShouldContain("Deploy a release to an environment.");
        (await DeploymentsAsync(releaseId)).ShouldBe("0", "nothing runs before a person confirms");

        var applied = Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan, confirmedPlanId: planId)));
        var taskId = applied["operations"]![0]!["data"]!["taskId"]!.GetValue<int>();

        applied["status"]!.GetValue<string>().ShouldBe("Applied", applied.ToJsonString());
        (await DeploymentsAsync(releaseId)).ShouldBe("1");
        (await ConfirmationOfAsync(planId)).ShouldBe("resend:Mcp");
        Data(await CallAsync(client, McpTools.GetTask, new { taskId }))["id"]!.GetValue<int>().ShouldBe(taskId);
    }

    [Fact]
    public async Task AHighPlan_Deploy_WithElicitation_AsksThePerson_AndAppliesOnTheirYes()
    {
        var asked = new List<string>();
        await using var client = await ConnectAsync(_agentKey, Answering(asked, "accept", true));
        var releaseId = await CreateReleaseAsync(_world);

        var plan = await PreviewAsync(client, McpTools.PlanDeploy, new { releaseId, environmentId = _world.EnvironmentId });
        var applied = Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan)));

        asked.Count.ShouldBe(1);
        asked[0].ShouldContain("Deploy a release to an environment.");
        applied["status"]!.GetValue<string>().ShouldBe("Applied", applied.ToJsonString());
        (await DeploymentsAsync(releaseId)).ShouldBe("1");
        (await ConfirmationOfAsync(applied["planId"]!.GetValue<string>())).ShouldBe("elicitation:Mcp");

        // The model retries with the same arguments: the stored apply held the person's answer, which the retry cannot carry, so it is not run again.
        var retried = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true);

        Structured(retried)["nextStep"]!.GetValue<string>().ShouldBe(McpNextSteps.AlreadyApplied);
        asked.Count.ShouldBe(1, "a retry of an applied plan asks nobody");
        (await DeploymentsAsync(releaseId)).ShouldBe("1");
    }

    // On a client the server can ask, only the person's answer confirms: a confirmedPlanId from the model (a guess, or the real id after the person
    // said no) is ignored and the person is asked again. A client the server cannot ask may still resend the same token: it was never used.
    [Fact]
    public async Task AHighPlan_Deploy_OnAClientThatCanBeAsked_OnlyThePersonsYesConfirms_ADeclineRunsNothing_AndTheTokenStaysUnused()
    {
        var asked = new List<string>();
        await using var declining = await ConnectAsync(_agentKey, Answering(asked, "decline", null));
        var releaseId = await CreateReleaseAsync(_world);
        var plan = await PreviewAsync(declining, McpTools.PlanDeploy, new { releaseId, environmentId = _world.EnvironmentId });

        var guessed = Data(await CallAsync(declining, McpTools.ApplyPlan, ApplyWith(plan, confirmedPlanId: "a-guessed-plan-id")));
        var planId = guessed["planId"]!.GetValue<string>();
        var resent = Data(await CallAsync(declining, McpTools.ApplyPlan, ApplyWith(plan, confirmedPlanId: planId)));

        asked.Count.ShouldBe(2, "both calls asked the person, the resend with the real plan id included");
        (guessed["status"]!.GetValue<string>(), guessed["reason"]!.GetValue<string>(), guessed["answer"]!.GetValue<string>()).ShouldBe(("NotApplied", "declined", "decline"));
        resent["status"]!.GetValue<string>().ShouldBe("NotApplied");
        (await DeploymentsAsync(releaseId)).ShouldBe("0");

        await using var resending = await ConnectAsync(_agentKey);

        Data(await CallAsync(resending, McpTools.ApplyPlan, ApplyWith(plan, confirmedPlanId: planId)))["status"]!.GetValue<string>().ShouldBe("Applied");
        (await DeploymentsAsync(releaseId)).ShouldBe("1");
        (await ConfirmationOfAsync(planId)).ShouldBe("resend:Mcp");
    }

    [Fact]
    public async Task AnAnswerWithAForgedOrExpiredState_IsRequestStateInvalid_AndRunsNothing()
    {
        await using var client = await ConnectAsync(_agentKey);
        var releaseId = await CreateReleaseAsync(_world);
        var plan = await PreviewAsync(client, McpTools.PlanDeploy, new { releaseId, environmentId = _world.EnvironmentId });
        var caller = Data(await CallAsync(client, McpTools.GetContext))["caller"]!;
        var expired = _fixture.Services.GetRequiredService<McpRequestStateCodec>().Seal(new McpRequestStatePayload { PlanId = "any", UserId = caller["userId"]!.GetValue<int>(), ApiKeyId = caller["apiKeyId"]!.GetValue<int>(), TokenHash = McpRequestStateCodec.TokenHash(plan.Token), ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds() });

        foreach (var state in new[] { "sqm1.eyJ2IjoxfQ.Zm9yZ2Vk", expired })
        {
            var answer = await AnswerAsync(client, ApplyWith(plan), state);

            answer.IsError.ShouldBe(true, Text(answer));
            Structured(answer)["errorKind"]!.GetValue<string>().ShouldBe("RequestStateInvalid");
        }

        (await DeploymentsAsync(releaseId)).ShouldBe("0");
    }

    // ── Drift, space policy, protection ─────────────────────────────────────

    [Fact]
    public async Task AResourceChangedBetweenPreviewAndApply_IsPlanDrifted_AndANewPreviewApplies()
    {
        await using var client = await ConnectAsync(_agentKey);
        var arguments = new { projectId = _world.ProjectId, channelId = _world.ChannelId, version = $"3.0.{Random.Shared.Next(1, 1_000_000)}" };
        var plan = await PreviewAsync(client, McpTools.PlanCreateRelease, arguments);

        await ExecuteAsync($"UPDATE project SET last_modified_date = last_modified_date + interval '1 second' WHERE id = {_world.ProjectId}");

        var drifted = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true);
        var again = await PreviewAsync(client, McpTools.PlanCreateRelease, arguments);

        Structured(drifted)["errorKind"]!.GetValue<string>().ShouldBe("PlanDrifted");
        Structured(drifted)["nextStep"]!.GetValue<string>().ShouldBe(McpNextSteps.PreviewAgain);
        Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(again)))["status"]!.GetValue<string>().ShouldBe("Applied");
    }

    // ReadOnly: a preview names the refusal as a blocker and offers nothing to apply, and a plan previewed before the space turned ReadOnly is
    // refused at apply. Disabled: even the preview is refused.
    [Fact]
    public async Task AReadOnlySpace_BlocksThePreview_AndRefusesTheApply_ADisabledSpaceRefusesThePreview()
    {
        await using var client = await ConnectAsync(_agentKey);
        var name = $"mcp-readonly-{Guid.NewGuid():N}";
        var plan = await PreviewAsync(client, McpTools.PlanCreateProject, await ProjectArgumentsAsync(name));

        try
        {
            await SetPolicyAsync(2);

            var blocked = Structured(await CallAsync(client, McpTools.PlanCreateProject, await ProjectArgumentsAsync(name)));

            blocked["applyWith"].ShouldBeNull();
            blocked["data"]!["operations"]![0]!["blockers"]![0]!["code"]!.GetValue<string>().ShouldBe("AiAgentWritesDisabled");
            Structured(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true))["errorKind"]!.GetValue<string>().ShouldBe("AiAgentWritesDisabled");

            await SetPolicyAsync(3);

            Structured(await CallAsync(client, McpTools.PlanCreateProject, await ProjectArgumentsAsync(name), expectError: true))["errorKind"]!.GetValue<string>().ShouldBe("AiAgentAccessDisabled");
        }
        finally
        {
            await SetPolicyAsync(1);
        }

        (await ScalarAsync($"SELECT count(*)::text FROM project WHERE name = '{name}'")).ShouldBe("0");
    }

    [Fact]
    public async Task ADeployToAProtectedEnvironment_NamesTheProtection_InThePreviewAndTheConfirmation()
    {
        var name = $"mcp-protected-{Guid.NewGuid():N}";
        var world = await DeliverySeed.CreateAsync(_fixture, name);
        var protect = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Put, $"/api/v2/environments/{world.EnvironmentId}/protection", new { spaceId = 1, isProtected = true });
        var releaseId = await CreateReleaseAsync(world);

        protect.Status.ShouldBe(HttpStatusCode.OK, protect.Raw);

        await using var client = await ConnectAsync(_agentKey);
        var plan = await PreviewAsync(client, McpTools.PlanDeploy, new { releaseId, environmentId = world.EnvironmentId });
        var unconfirmed = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true);

        Data(plan.Result)["operations"]![0]!["riskReasons"]!.AsArray().Select(r => r!["environmentId"]!.GetValue<int>()).ShouldBe([world.EnvironmentId]);
        Text(unconfirmed).ShouldContain($"touches protected environment {name}-environment (#{world.EnvironmentId})");
        (await DeploymentsAsync(releaseId)).ShouldBe("0");
    }

    // ── Target enrollment ───────────────────────────────────────────────────

    // A High plan: a person confirms it; then its result holds the install commands with the ticket, and the next step says how to run them
    // and to confirm the target with the list tool.
    [Fact]
    public async Task AnEnrollmentPlan_IsConfirmed_ThenAppliesWithInstallCommands_AndSaysToRunThemThenListTargets()
    {
        await using var client = await ConnectAsync(_agentKey);

        var plan = await PreviewAsync(client, McpTools.PlanEnrollTarget, new { kind = "KubernetesAgent", environmentIds = new[] { _world.EnvironmentId }, roles = new[] { "k8s" }, serverUrl = "https://squid.example", serverCommsUrl = "https://squid.example:10943", spaceId = 1 });
        var unconfirmed = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true);
        var planId = Structured(unconfirmed)["data"]!["planId"]!.GetValue<string>();
        var applied = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan, confirmedPlanId: planId));
        var ticket = Data(applied)["operations"]![0]!["data"]!;

        Data(plan.Result)["risk"]!.GetValue<string>().ShouldBe("High");
        Structured(unconfirmed)["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        ticket["installCommands"]!.AsArray().ShouldContain(c => c!["content"]!.GetValue<string>().Contains($"tentacle.apiKey=\"{ticket["ticket"]!.GetValue<string>()}\""));
        Structured(applied)["nextStep"]!.GetValue<string>().ShouldContain(McpTools.ListTargets);
        (await ScalarAsync($"SELECT count(*)::text FROM event WHERE category = 27 AND references_json->>'TicketId' = '{ticket["ticketId"]!.GetValue<string>()}'")).ShouldBe("1");
    }

    [Fact]
    public async Task AutoDeployToAllEnvironments_WarnsAboutProtectedEnvironmentsInPreviewAndConfirmation()
    {
        var protect = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Put, $"/api/v2/environments/{_world.EnvironmentId}/protection", new { spaceId = 1, isProtected = true });
        protect.Status.ShouldBe(HttpStatusCode.OK, protect.Raw);

        await using var client = await ConnectAsync(_agentKey);
        var plan = await PreviewAsync(client, McpTools.PlanCreateTrigger, new
        {
            projectId = _world.ProjectId, name = "Auto deploy", triggerType = "DeploymentTarget", actionType = "AutoDeploy",
            configuration = new { schemaVersion = 1, environmentIds = Array.Empty<int>() }
        });
        var unconfirmed = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true);

        Data(plan.Result)["operations"]![0]!["riskReasons"]!.AsArray().Select(r => r!["environmentId"]!.GetValue<int>()).ShouldContain(_world.EnvironmentId);
        Structured(unconfirmed)["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        Text(unconfirmed).ShouldContain($"touches protected environment {_worldName}-environment (#{_world.EnvironmentId})");
    }

    [Fact]
    public async Task GitRepositoryTrigger_CanBeDiscovered_Planned_ConfirmedAndReadOverMcp()
    {
        const string url = "https://example.com/team/app.git";
        const string branch = "main";
        const string includePath = "src/**";
        const string excludePath = "src/generated/**";
        var (projectId, channelId) = (_world.ProjectId, _world.ChannelId);

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var processId = await repository.Query<Project>(p => p.Id == projectId).Select(p => p.DeploymentProcessId).SingleAsync();
            var builder = new TestDataBuilder(repository, unitOfWork);
            var step = await builder.CreateDeploymentStepAsync(processId, 1, "Deploy app");
            var action = await builder.CreateDeploymentActionAsync(step.Id, 1, "Deploy app");

            await builder.CreateActionPropertiesAsync(action.Id, ("Squid.Action.Git.RepositoryUrl", url), ("Squid.Action.Git.Reference", branch));
        });

        await using var client = await ConnectAsync(_agentKey);
        var result = await CallAsync(client, McpTools.CallRead, new { operationId = "ProjectTrigger_GetGitTriggerSources", routeValues = new { projectId } });
        var source = Data(result)["items"]!.AsArray().ShouldHaveSingleItem()!;
        (source["repositoryUrl"]!.GetValue<string>(), source["defaultBranch"]!.GetValue<string>(), source["isAvailable"]!.GetValue<bool>()).ShouldBe((url, branch, true));

        var invalid = await CallAsync(client, McpTools.PlanCreateTrigger, TriggerArguments("/absolute/path"));
        Data(invalid)["operations"]![0]!["blockers"]!.AsArray().ShouldContain(issue => issue!["code"]!.GetValue<string>() == PlanIssueCodes.ValidationFailed);
        Structured(invalid)["applyWith"].ShouldBeNull();

        var plan = await PreviewAsync(client, McpTools.PlanCreateTrigger, TriggerArguments(includePath));
        Data(plan.Result)["requiresConfirmation"]!.GetValue<bool>().ShouldBeTrue();
        var unconfirmed = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true);
        Structured(unconfirmed)["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        Text(unconfirmed).ShouldContain(url);
        Text(unconfirmed).ShouldContain(includePath);
        Text(unconfirmed).ShouldContain(excludePath);
        var planId = Data(unconfirmed)["planId"]!.GetValue<string>();
        Data(await CallAsync(client, McpTools.ListTriggers, new { projectId }))["items"]!.AsArray().ShouldBeEmpty();

        var applied = Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan, confirmedPlanId: planId)));
        applied["status"]!.GetValue<string>().ShouldBe("Applied", applied.ToJsonString());
        var id = applied["operations"]![0]!["data"]!["id"]!.GetValue<int>();
        var list = Data(await CallAsync(client, McpTools.ListTriggers, new { projectId }));
        list["items"]!.AsArray().ShouldHaveSingleItem()!["id"]!.GetValue<int>().ShouldBe(id);

        var detail = Data(await CallAsync(client, McpTools.CallRead, new { operationId = "ProjectTrigger_GetProjectTrigger", routeValues = new { id }, query = new { projectId } }));
        var configuration = detail["configuration"]!;
        configuration["channelId"]!.GetValue<int>().ShouldBe(channelId);
        var saved = configuration["repositories"]!.AsArray().ShouldHaveSingleItem()!;
        (saved["url"]!.GetValue<string>(), saved["branch"]!.GetValue<string>()).ShouldBe((url, branch));
        saved["includePaths"]![0]!.GetValue<string>().ShouldBe(includePath);
        saved["excludePaths"]![0]!.GetValue<string>().ShouldBe(excludePath);
        var history = Data(await CallAsync(client, McpTools.CallRead, new { operationId = "ProjectTrigger_GetProjectTriggerHistory", routeValues = new { id }, query = new { projectId } }));
        history["items"]!.AsArray().ShouldBeEmpty();

        object TriggerArguments(string path) => new
        {
            projectId, name = "Watch app changes", triggerType = "GitRepository", actionType = "CreateRelease", isDisabled = true,
            configuration = new { schemaVersion = 1, channelId, repositories = new[] { new { url, branch, includePaths = new[] { path }, excludePaths = new[] { excludePath } } } }
        };
    }

    [Theory]
    [InlineData(false, "web")]
    [InlineData(false, "")]
    [InlineData(true, "web")]
    public async Task ExternalFeedTrigger_CanBeDiscovered_Planned_ConfirmedAndReadOverMcp(bool helm, string packageReferenceName)
    {
        const string actionName = "Deploy";
        var (projectId, channelId) = (_world.ProjectId, _world.ChannelId);
        var feedName = $"mcp-trigger-{Guid.NewGuid():N}";

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var processId = await repository.Query<Project>(p => p.Id == projectId).Select(p => p.DeploymentProcessId).SingleAsync();
            var feed = new ExternalFeed { SpaceId = _world.SpaceId, Name = feedName, Slug = feedName, FeedType = helm ? "Helm" : "Docker", FeedUri = "https://example.invalid/packages" };
            await repository.InsertAsync(feed);
            await unitOfWork.SaveChangesAsync();

            var builder = new TestDataBuilder(repository, unitOfWork);
            var step = await builder.CreateDeploymentStepAsync(processId, 1, actionName);
            var action = await builder.CreateDeploymentActionAsync(step.Id, 1, actionName);

            if (helm)
                await builder.CreateActionPropertiesAsync(action.Id, (SpecialVariables.Action.PackageFeedId, feed.Id.ToString()), (SpecialVariables.Action.PackageId, packageReferenceName));
            else
                await builder.CreateActionPropertiesAsync(action.Id, (KubernetesProperties.Containers,
                    JsonSerializer.Serialize(new[] { new { Name = packageReferenceName, PackageId = "team/web", FeedId = feed.Id.ToString() } })));
        });

        await using var client = await ConnectAsync(_agentKey);
        var types = Data(await CallAsync(client, McpTools.CallRead, new { operationId = "ProjectTrigger_GetProjectTriggerTypes", query = new { projectId } }));
        types["items"]!.AsArray().ShouldContain(item => item!["triggerType"]!.GetValue<string>() == "ExternalFeed" && item["actionType"]!.GetValue<string>() == "CreateRelease");

        var references = Data(await CallAsync(client, McpTools.CallRead, new { operationId = "DeploymentProcess_GetPackageReferences", routeValues = new { projectId }, query = new { channelId } }));
        var reference = references["packageReferences"]!.AsArray().ShouldHaveSingleItem()!;
        (reference["actionName"]!.GetValue<string>(), reference["packageReferenceName"]!.GetValue<string>()).ShouldBe((actionName, packageReferenceName));

        var invalid = await CallAsync(client, McpTools.PlanCreateTrigger, TriggerArguments("missing"));
        Data(invalid)["operations"]![0]!["blockers"]!.AsArray().ShouldContain(issue => issue!["code"]!.GetValue<string>() == PlanIssueCodes.ValidationFailed);
        Structured(invalid)["applyWith"].ShouldBeNull();

        var plan = await PreviewAsync(client, McpTools.PlanCreateTrigger, TriggerArguments(packageReferenceName));
        Data(plan.Result)["requiresConfirmation"]!.GetValue<bool>().ShouldBeTrue();
        Text(plan.Result).ShouldContain("The first poll establishes a baseline");
        Text(plan.Result).ShouldContain(packageReferenceName.Length == 0 ? "Watch primary package" : "Watch package reference");
        var unconfirmed = await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan), expectError: true);
        var planId = Data(unconfirmed)["planId"]!.GetValue<string>();
        var before = Data(await CallAsync(client, McpTools.ListTriggers, new { projectId }));
        before["items"]!.AsArray().ShouldBeEmpty();

        var applied = Data(await CallAsync(client, McpTools.ApplyPlan, ApplyWith(plan, confirmedPlanId: planId)));
        applied["status"]!.GetValue<string>().ShouldBe("Applied", applied.ToJsonString());
        var id = applied["operations"]![0]!["data"]!["id"]!.GetValue<int>();
        var list = Data(await CallAsync(client, McpTools.ListTriggers, new { projectId }));
        list["items"]!.AsArray().ShouldHaveSingleItem()!["id"]!.GetValue<int>().ShouldBe(id);

        var detail = Data(await CallAsync(client, McpTools.CallRead, new { operationId = "ProjectTrigger_GetProjectTrigger", routeValues = new { id }, query = new { projectId } }));
        detail["configuration"]!["channelId"]!.GetValue<int>().ShouldBe(channelId);
        detail["configuration"]!["sources"]![0]!["packageReferenceName"]!.GetValue<string>().ShouldBe(packageReferenceName);
        var history = Data(await CallAsync(client, McpTools.CallRead, new { operationId = "ProjectTrigger_GetProjectTriggerHistory", routeValues = new { id }, query = new { projectId } }));
        history["items"]!.AsArray().ShouldBeEmpty();

        object TriggerArguments(string package) => new { projectId, name = "Watch web", triggerType = "ExternalFeed", actionType = "CreateRelease", configuration = new { schemaVersion = 1, channelId, sources = new[] { new { actionName, packageReferenceName = package } } } };
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private sealed record Preview(CallToolResult Result, JsonObject ApplyWith)
    {
        public string Token => ApplyWith["token"]!.GetValue<string>();
    }

    private async Task<McpClient> ConnectAsync(string apiKey, Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> elicitation = null)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_fixture.BaseAddress, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = apiKey, ["X-Space-Id"] = "1" } });
        var options = new McpClientOptions { ProtocolVersion = CurrentProtocol };

        if (elicitation != null) options.Handlers = new McpClientHandlers { ElicitationHandler = elicitation };

        return await McpClient.CreateAsync(transport, options);
    }

    private static Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> Answering(List<string> asked, string action, bool? confirm) => (question, _) =>
    {
        asked.Add(question.Message);

        return ValueTask.FromResult(new ElicitResult { Action = action, Content = confirm == null ? null : new Dictionary<string, JsonElement> { [McpConfirmation.InputKey] = JsonSerializer.SerializeToElement(confirm.Value) } });
    };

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

    // A tools/call that comes back with a request state and an accepting answer, as an MRTR client sends its retry.
    private static async Task<CallToolResult> AnswerAsync(McpClient client, JsonObject arguments, string state)
    {
        var answer = JsonSerializer.SerializeToNode(new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement> { [McpConfirmation.InputKey] = JsonSerializer.SerializeToElement(true) } });
        var parameters = new JsonObject { ["name"] = McpTools.ApplyPlan, ["arguments"] = arguments.DeepClone(), ["requestState"] = state, ["inputResponses"] = new JsonObject { [McpConfirmation.InputKey] = answer } };
        var response = await client.SendRequestAsync(new JsonRpcRequest { Method = RequestMethods.ToolsCall, Params = parameters });

        return response.Result.Deserialize<CallToolResult>(McpJsonUtilities.DefaultOptions)!;
    }

    private static JsonNode Data(CallToolResult result) => Structured(result)["data"]!;

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private async Task<object> ProjectArgumentsAsync(string name) => new
    {
        project = new
        {
            name,
            slug = name,
            json = "{}",
            spaceId = 1,
            lifecycleId = int.Parse(await ScalarAsync($"SELECT id::text FROM lifecycle WHERE name = '{_worldName}-lifecycle'")),
            projectGroupId = int.Parse(await ScalarAsync($"SELECT id::text FROM project_group WHERE name = '{_worldName}-group'"))
        }
    };

    private async Task<int> CreateReleaseAsync(DeliveryWorld world)
    {
        var release = await _api.PostAsync(_administrator, "/api/v2/releases", new { version = $"1.0.{Random.Shared.Next(1, 1_000_000)}", projectId = world.ProjectId, channelId = world.ChannelId });

        return release.Data?["id"]?.GetValue<int>() ?? throw new InvalidOperationException($"release was not created: {release.Raw}");
    }

    private async Task SetPolicyAsync(int access)
    {
        // A system administrator is no member of the space, so it names the space in the body instead of X-Space-Id.
        var set = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = access, mediumRiskMode = 1 });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/users/me/api-keys") { Content = new StringContent(JsonSerializer.Serialize(new { purpose = $"mcp plan e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }), Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, raw);

        return JsonNode.Parse(raw)!["data"]!["apiKey"]!.GetValue<string>();
    }

    // ── Database ────────────────────────────────────────────────────────────

    private Task<string> DeploymentsAsync(int releaseId) => ScalarAsync($"SELECT count(*)::text FROM deployment WHERE release_id = {releaseId}");

    private Task<string> ConfirmationOfAsync(string planId) => ScalarAsync($"SELECT (references_json->>'ConfirmationMethod') || ':' || (references_json->>'Origin') FROM event WHERE category = {PlanAppliedCategory} AND references_json->>'PlanId' = '{planId}'");

    private Task<string> ScalarAsync(string sql) => _fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });

    private Task ExecuteAsync(string sql) => _fixture.Run<SquidDbContext, int>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return await command.ExecuteNonQueryAsync();
    });
}
