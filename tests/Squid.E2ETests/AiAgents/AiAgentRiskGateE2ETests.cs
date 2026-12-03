using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Microsoft.Extensions.DependencyInjection;
using Squid.Api.OpenApi;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.OpenApi;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Xunit;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: the AI-agent risk gate over HTTP through the production API host (JWT and API-key authentication, canonical routes, the
/// whole Mediator pipe, the exception filter) on a TestServer over a real, isolated Postgres database. A Space Owner holds a JWT, a User key and
/// an AiAgent key created through <c>POST api/v2/users/me/api-keys</c>; a system administrator sets the space's agent policy through
/// <c>PUT api/v2/spaces/agent-policy</c>. An agent's direct Medium change is 428 PlanRequired and the same change previewed and applied succeeds; a
/// direct Low change needs an Idempotency-Key; a protected environment raises a plan to confirmation (at preview, or at apply when it became
/// protected after the preview); a ReadOnly space refuses the agent's writes but not its reads. The User key and the JWT send the same direct
/// calls exactly as before.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class AiAgentRiskGateE2ETests : IClassFixture<ApiHostE2EFixture<AiAgentRiskGateE2ETests>>, IAsyncLifetime
{
    private const string Environments = "/api/v2/environments";
    private const string Policy = "/api/v2/spaces/agent-policy";

    private readonly ApiHostE2EFixture<AiAgentRiskGateE2ETests> _fixture;

    private RoutingCaller _owner;
    private RoutingCaller _agent;
    private int _agentKeyId;
    private DeliveryCaller _administrator;

    public AiAgentRiskGateE2ETests(ApiHostE2EFixture<AiAgentRiskGateE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        (_agentKeyId, var agentKey) = await CreateOwnersAgentKeyAsync();
        _agent = _owner with { ApiKey = agentKey };
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);

        await ExecuteAsync("DELETE FROM space_agent_policy");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public enum Caller
    {
        Jwt,
        UserKey,
        AiAgentKey
    }

    // ── Direct calls ────────────────────────────────────────────────────────

    [Fact]
    public async Task AnAgentsDirectMediumChange_Is428PlanRequired_AndThePlannedOneApplies()
    {
        var id = await CreateEnvironmentAsync($"medium-{Guid.NewGuid():N}");
        var renamed = $"renamed-{Guid.NewGuid():N}";

        var direct = await SendAsync(Caller.AiAgentKey, HttpMethod.Put, $"{Environments}/{id}", new { name = renamed, slug = renamed }, key: $"k-{Guid.NewGuid():N}");

        direct.Status.ShouldBe((HttpStatusCode)428, direct.Raw);
        direct.Body!["errorKind"]!.GetValue<string>().ShouldBe("PlanRequired");
        direct.Body["msg"]!.GetValue<string>().ShouldContain("api/v2/plans");
        (await NameOfAsync(id)).ShouldNotBe(renamed);
        (await KeysReservedAsync()).ShouldBe(0L);

        var operations = new object[] { Rename("upd", id, renamed) };
        var plan = await PlanAsync(Caller.AiAgentKey, operations);
        var applied = await ApplyAsync(Caller.AiAgentKey, operations, plan.Token);

        plan.RequiresConfirmation.ShouldBeFalse("a Medium plan needs no person");
        applied.Status.ShouldBe(HttpStatusCode.OK, applied.Raw);
        applied.Data!["status"]!.GetValue<int>().ShouldBe(1, applied.Raw);
        (await NameOfAsync(id)).ShouldBe(renamed);
    }

    [Fact]
    public async Task AnAgentsDirectLowChange_Is428WithoutAKey_AndRunsOnceWithOne()
    {
        var refused = $"no-key-{Guid.NewGuid():N}";
        var created = $"with-key-{Guid.NewGuid():N}";
        var key = $"k-{Guid.NewGuid():N}";

        var withoutKey = await SendAsync(Caller.AiAgentKey, HttpMethod.Post, Environments, new { name = refused, slug = refused });
        var withKey = await SendAsync(Caller.AiAgentKey, HttpMethod.Post, Environments, new { name = created, slug = created }, key: key);
        var retried = await SendAsync(Caller.AiAgentKey, HttpMethod.Post, Environments, new { name = created, slug = created }, key: key);

        withoutKey.Status.ShouldBe((HttpStatusCode)428, withoutKey.Raw);
        withoutKey.Body!["errorKind"]!.GetValue<string>().ShouldBe("IdempotencyKeyRequired");
        withKey.Status.ShouldBe(HttpStatusCode.Created, withKey.Raw);
        retried.Header("Idempotent-Replayed").ShouldBe("true");
        (await ScalarAsync($"SELECT count(*)::text FROM environment WHERE name IN ('{refused}', '{created}')")).ShouldBe("1");
    }

    // The same calls, by a person's JWT or a User key: no plan, no key, exactly as before this gate existed.
    [Theory]
    [InlineData(Caller.Jwt)]
    [InlineData(Caller.UserKey)]
    public async Task APersonsSameDirectCalls_AreUnchanged_WhateverThePolicyOrProtection(Caller caller)
    {
        var id = await CreateEnvironmentAsync($"person-{Guid.NewGuid():N}");
        await ProtectAsync(id);
        await SetPolicyAsync(3, 1);
        var renamed = $"renamed-{Guid.NewGuid():N}";
        var created = $"created-{Guid.NewGuid():N}";

        var update = await SendAsync(caller, HttpMethod.Put, $"{Environments}/{id}", new { name = renamed, slug = renamed });
        var create = await SendAsync(caller, HttpMethod.Post, Environments, new { name = created, slug = created });

        update.Status.ShouldBe(HttpStatusCode.OK, update.Raw);
        create.Status.ShouldBe(HttpStatusCode.Created, create.Raw);
        update.Header("Idempotent-Replayed").ShouldBeNull();
        (await NameOfAsync(id)).ShouldBe(renamed);
        (await KeysReservedAsync()).ShouldBe(0L);
    }

    // ── Protected environments ──────────────────────────────────────────────

    [Fact]
    public async Task APlanTouchingAProtectedEnvironment_IsHigh_AndApplies_OnlyOnceConfirmed()
    {
        var id = await CreateEnvironmentAsync($"prod-{Guid.NewGuid():N}");
        await ProtectAsync(id);
        var renamed = $"renamed-{Guid.NewGuid():N}";
        var operations = new object[] { Rename("upd", id, renamed) };

        var direct = await SendAsync(Caller.AiAgentKey, HttpMethod.Put, $"{Environments}/{id}", new { name = renamed, slug = renamed }, key: $"k-{Guid.NewGuid():N}");
        var plan = await PlanAsync(Caller.AiAgentKey, operations);
        var unconfirmed = await ApplyAsync(Caller.AiAgentKey, operations, plan.Token);

        direct.Status.ShouldBe((HttpStatusCode)428, direct.Raw);
        plan.Risk.ShouldBe(3, "a protected environment raises an agent's plan to High");
        plan.RequiresConfirmation.ShouldBeTrue();
        unconfirmed.Status.ShouldBe(HttpStatusCode.Conflict, unconfirmed.Raw);
        unconfirmed.Body!["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        unconfirmed.Data!["operations"]![0]!["riskReasons"]![0]!["environmentId"]!.GetValue<int>().ShouldBe(id);
        (await NameOfAsync(id)).ShouldNotBe(renamed);

        var confirmed = await ApplyAsync(Caller.AiAgentKey, operations, plan.Token, unconfirmed.Data["planId"]!.GetValue<string>(), "harness-prompt");

        confirmed.Status.ShouldBe(HttpStatusCode.OK, confirmed.Raw);
        (await NameOfAsync(id)).ShouldBe(renamed);
    }

    [Fact]
    public async Task AnEnvironmentProtectedAfterThePreview_RaisesTheApplyToConfirmation_NeverAppliedAtTheLowerRisk()
    {
        var id = await CreateEnvironmentAsync($"later-{Guid.NewGuid():N}");
        var renamed = $"renamed-{Guid.NewGuid():N}";
        var operations = new object[] { Rename("upd", id, renamed) };
        var plan = await PlanAsync(Caller.AiAgentKey, operations);

        // Protected without touching the stamp the plan's fingerprint reads, as protection of an environment the plan does not name would be.
        await ExecuteAsync($"UPDATE environment SET is_protected = true WHERE id = {id}");

        var unconfirmed = await ApplyAsync(Caller.AiAgentKey, operations, plan.Token);

        plan.Risk.ShouldBe(2);
        unconfirmed.Status.ShouldBe(HttpStatusCode.Conflict, unconfirmed.Raw);
        unconfirmed.Body!["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        unconfirmed.Data!["risk"]!.GetValue<int>().ShouldBe(3, "the confirmation shows the risk as it is now");
        (await NameOfAsync(id)).ShouldNotBe(renamed);

        var confirmed = await ApplyAsync(Caller.AiAgentKey, operations, plan.Token, unconfirmed.Data["planId"]!.GetValue<string>(), "resend");

        confirmed.Status.ShouldBe(HttpStatusCode.OK, confirmed.Raw);
        (await NameOfAsync(id)).ShouldBe(renamed);
    }

    [Fact]
    public async Task ProtectingANamedEnvironmentAfterThePreview_Is409PlanDrifted()
    {
        var id = await CreateEnvironmentAsync($"drift-{Guid.NewGuid():N}");
        var operations = new object[] { Rename("upd", id, $"renamed-{Guid.NewGuid():N}") };
        var plan = await PlanAsync(Caller.AiAgentKey, operations);
        await ProtectAsync(id);

        var drifted = await ApplyAsync(Caller.AiAgentKey, operations, plan.Token);

        drifted.Status.ShouldBe(HttpStatusCode.Conflict, drifted.Raw);
        drifted.Body!["errorKind"]!.GetValue<string>().ShouldBe("PlanDrifted");
    }

    // ── Space policy ────────────────────────────────────────────────────────

    [Fact]
    public async Task AReadOnlySpace_RefusesTheAgentsWrites_403_ButNotItsReadsOrPreviews()
    {
        var id = await CreateEnvironmentAsync($"ro-{Guid.NewGuid():N}");
        var name = $"ro-create-{Guid.NewGuid():N}";
        await SetPolicyAsync(2, 1);

        var write = await SendAsync(Caller.AiAgentKey, HttpMethod.Post, Environments, new { name, slug = name }, key: $"k-{Guid.NewGuid():N}");
        var read = await SendAsync(Caller.AiAgentKey, HttpMethod.Get, $"{Environments}/{id}");
        var policy = await SendAsync(Caller.AiAgentKey, HttpMethod.Get, Policy);
        var preview = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, "/api/v2/plans", new { operations = new object[] { Rename("upd", id, "x") } });

        write.Status.ShouldBe(HttpStatusCode.Forbidden, write.Raw);
        write.Body!["errorKind"]!.GetValue<string>().ShouldBe("AiAgentWritesDisabled");
        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        policy.Data!["agentAccess"]!.GetValue<int>().ShouldBe(2);
        preview.Status.ShouldBe(HttpStatusCode.OK, preview.Raw);
        preview.Data!["operations"]![0]!["blockers"]![0]!["code"]!.GetValue<string>().ShouldBe("AiAgentWritesDisabled");
        (await ScalarAsync($"SELECT count(*)::text FROM environment WHERE name = '{name}'")).ShouldBe("0");
        (await KeysReservedAsync()).ShouldBe(0L);
    }

    [Fact]
    public async Task ADisabledSpace_RefusesTheAgentEverything_403()
    {
        await SetPolicyAsync(3, 1);

        var read = await SendAsync(Caller.AiAgentKey, HttpMethod.Get, Environments);

        read.Status.ShouldBe(HttpStatusCode.Forbidden, read.Raw);
        read.Body!["errorKind"]!.GetValue<string>().ShouldBe("AiAgentAccessDisabled");
    }

    [Fact]
    public async Task ThePolicy_IsReadByAnyMember_AndSetOnlyByAPersonWithSpaceEdit()
    {
        var defaults = await SendAsync(Caller.Jwt, HttpMethod.Get, Policy);
        var administratorsAgentKey = await CreateAgentKeyAsync(_administrator.Jwt);
        var byAgent = await Send(null, administratorsAgentKey, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = 2, mediumRiskMode = 2 }, null, spaceHeader: false);
        var byOwner = await SendAsync(Caller.Jwt, HttpMethod.Put, Policy, new { agentAccess = 2, mediumRiskMode = 2 });
        var byAdministrator = await SetPolicyAsync(2, 2);

        defaults.Status.ShouldBe(HttpStatusCode.OK, defaults.Raw);
        defaults.Data!["agentAccess"]!.GetValue<int>().ShouldBe(1);
        defaults.Data["mediumRiskMode"]!.GetValue<int>().ShouldBe(1);
        defaults.Data["isDefault"]!.GetValue<bool>().ShouldBeTrue();
        byAgent.Status.ShouldBe(HttpStatusCode.Forbidden, byAgent.Raw);
        byAgent.Body!["errorKind"]!.GetValue<string>().ShouldBe("HumanOnlyOperation", "even an administrator's AI agent may not widen its own access");
        byOwner.Status.ShouldBe(HttpStatusCode.Forbidden, byOwner.Raw);
        byOwner.Body!["missingPermission"]!.GetValue<string>().ShouldBe("SpaceEdit");
        byAdministrator.Data!["agentAccess"]!.GetValue<int>().ShouldBe(2);
        (await SendAsync(Caller.Jwt, HttpMethod.Get, Policy)).Data!["isDefault"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Fact]
    public async Task MediumDirectMode_LetsTheAgentSendAMediumChangeWithAKey()
    {
        var id = await CreateEnvironmentAsync($"direct-{Guid.NewGuid():N}");
        var renamed = $"renamed-{Guid.NewGuid():N}";
        await SetPolicyAsync(1, 2);

        var direct = await SendAsync(Caller.AiAgentKey, HttpMethod.Put, $"{Environments}/{id}", new { name = renamed, slug = renamed }, key: $"k-{Guid.NewGuid():N}");

        direct.Status.ShouldBe(HttpStatusCode.OK, direct.Raw);
        (await NameOfAsync(id)).ShouldBe(renamed);
    }

    // A variable scoped to Production BY NAME (in another case) is applied there at deploy time, so it reaches Production: sent directly it
    // needs a plan even where Medium changes may go directly, and planned it needs a person's confirmation.
    [Fact]
    public async Task AVariableScopedToAProtectedEnvironmentByName_NeedsAPlanAndConfirmation()
    {
        var world = await DeliverySeed.CreateAsync(_fixture, $"by-name-{Guid.NewGuid():N}"[..20]);
        var variableSetId = int.Parse(await ScalarAsync($"SELECT variable_set_id::text FROM project WHERE id = {world.ProjectId}"));
        var environmentName = await ScalarAsync($"SELECT name FROM environment WHERE id = {world.EnvironmentId}");
        await ProtectAsync(world.EnvironmentId);
        await SetPolicyAsync(1, 2);
        var body = new { name = "vars", ownerId = world.ProjectId, ownerType = 1, variables = new object[] { new { name = "DbPassword", value = "by-name", scopes = new[] { new { scopeType = 1, scopeValue = environmentName.ToUpperInvariant() } } } } };

        var direct = await SendAsync(Caller.AiAgentKey, HttpMethod.Put, $"/api/v2/variable-sets/{variableSetId}", body, key: $"k-{Guid.NewGuid():N}");
        var plan = await PlanAsync(Caller.AiAgentKey, [new { @ref = "vars", operationId = "VariableSet_UpdateVariableSet", routeValues = new { id = variableSetId }, body }]);

        direct.Status.ShouldBe((HttpStatusCode)428, direct.Raw);
        direct.Body!["errorKind"]!.GetValue<string>().ShouldBe("PlanRequired");
        plan.Risk.ShouldBe(3);
        plan.RequiresConfirmation.ShouldBeTrue();
        (await ScalarAsync($"SELECT count(*)::text FROM variable WHERE variable_set_id = {variableSetId} AND value = 'by-name'")).ShouldBe("0");
    }

    // ── Spaces ──────────────────────────────────────────────────────────────

    // The space a call names is the caller's to choose; the space its resources are in is not. An administrator's AI agent (authorization lets
    // it into every space) sending without X-Space-Id and with spaceId 0 is still held to the policy of the space the environment is in.
    [Fact]
    public async Task NamingNoSpace_DoesNotEscapeThePolicyOfTheSpaceTheResourceIsIn()
    {
        var id = await CreateEnvironmentAsync($"nameless-{Guid.NewGuid():N}");
        var administratorsAgentKey = await CreateAgentKeyAsync(_administrator.Jwt);
        await SetPolicyAsync(3, 2);

        var update = await Send(null, administratorsAgentKey, HttpMethod.Put, $"{Environments}/{id}", new { spaceId = 0, name = "renamed", slug = $"renamed-{Guid.NewGuid():N}" }, $"k-{Guid.NewGuid():N}", spaceHeader: false);

        update.Status.ShouldBe(HttpStatusCode.Forbidden, update.Raw);
        update.Body!["errorKind"]!.GetValue<string>().ShouldBe("AiAgentAccessDisabled");
        (await NameOfAsync(id)).ShouldNotBe("renamed");
    }

    // An administrator's agent (authorization lets it into every space) planning without a space is refused: no space is never "any space".
    // Sent with the space, the plan finds the protected environment where it is and is High.
    [Fact]
    public async Task APlanSentWithoutASpace_IsRefused_AndWithOneItFindsTheProtectedEnvironment()
    {
        var id = await CreateEnvironmentAsync($"nameless-prod-{Guid.NewGuid():N}");
        await ProtectAsync(id);
        var operations = new object[] { new { @ref = "upd", operationId = "Environment_UpdateEnvironment", routeValues = new { id }, body = new { spaceId = 0, name = "renamed", slug = $"renamed-{Guid.NewGuid():N}" } } };

        var administratorsAgentKey = await CreateAgentKeyAsync(_administrator.Jwt);

        var nowhere = await Send(null, administratorsAgentKey, HttpMethod.Post, "/api/v2/plans", new { operations }, null, spaceHeader: false);
        var plan = await Send(null, administratorsAgentKey, HttpMethod.Post, "/api/v2/plans", new { spaceId = 1, operations }, null, spaceHeader: false);

        nowhere.Status.ShouldBe(HttpStatusCode.Forbidden, nowhere.Raw);
        nowhere.Body!["errorKind"]!.GetValue<string>().ShouldBe("AiAgentSpaceUnresolved");
        nowhere.Body["msg"]!.GetValue<string>().ShouldContain("X-Space-Id");
        plan.Status.ShouldBe(HttpStatusCode.OK, plan.Raw);
        plan.Data!["risk"]!.GetValue<int>().ShouldBe(3, plan.Raw);
        plan.Data["requiresConfirmation"]!.GetValue<bool>().ShouldBeTrue();
    }

    // A machine policy created "in space 0" would land in the default space: an agent is refused, and nothing is written.
    [Fact]
    public async Task AMachinePolicyCreatedInSpaceZero_IsRefusedToAnAdministratorsAgent()
    {
        var administratorsAgentKey = await CreateAgentKeyAsync(_administrator.Jwt);
        var name = $"zero-{Guid.NewGuid():N}";

        var created = await Send(null, administratorsAgentKey, HttpMethod.Post, "/api/v2/machine-policies", new { machinePolicy = new { spaceId = 0, name } }, $"k-{Guid.NewGuid():N}", spaceHeader: false);

        created.Status.ShouldBe(HttpStatusCode.Forbidden, created.Raw);
        created.Body!["errorKind"]!.GetValue<string>().ShouldBe("AiAgentSpaceUnresolved");
        (await ScalarAsync($"SELECT count(*)::text FROM machine_policy WHERE name = '{name}'")).ShouldBe("0");
    }

    // A legacy list naming space 0 answers every space's rows to someone allowed everywhere (no space at all is already refused by
    // authorization); an agent is refused instead, and the administrator itself lists as before.
    [Theory]
    [InlineData("/api/environments/list?spaceId=0")]
    [InlineData("/api/projects/list?spaceId=0")]
    public async Task ALegacyListOfSpaceZero_IsRefusedToAnAdministratorsAgent(string path)
    {
        var administratorsAgentKey = await CreateAgentKeyAsync(_administrator.Jwt);

        var byAgent = await Send(null, administratorsAgentKey, HttpMethod.Get, path, null, null, spaceHeader: false);
        var byAdministrator = await Send(_administrator.Jwt, null, HttpMethod.Get, path, null, null, spaceHeader: false);

        byAgent.Body!["code"]!.GetValue<int>().ShouldBe(403, byAgent.Raw);
        byAgent.Body["errorKind"]!.GetValue<string>().ShouldBe("AiAgentSpaceUnresolved");
        byAgent.Raw.ShouldNotContain("healthCheck", Case.Insensitive);
        byAdministrator.Body!["code"]!.GetValue<int>().ShouldBe(200, byAdministrator.Raw);
    }

    [Fact]
    public async Task ATaskOfADisabledSpace_IsRefusedToTheAgent_ThoughItsRoutesNameNoSpace()
    {
        var task = await InsertTaskAsync();
        await SetPolicyAsync(3, 1);

        var read = await Send(null, _agent.ApiKey, HttpMethod.Get, $"/api/v2/tasks/{task}", null, null, spaceHeader: false);
        var byPerson = await Send(_owner.Jwt, null, HttpMethod.Get, $"/api/v2/tasks/{task}", null, null, spaceHeader: false);

        read.Status.ShouldBe(HttpStatusCode.Forbidden, read.Raw);
        read.Body!["errorKind"]!.GetValue<string>().ShouldBe("AiAgentAccessDisabled");
        byPerson.Status.ShouldNotBe(HttpStatusCode.Forbidden, byPerson.Raw);
    }

    // ── What a plan can hold ────────────────────────────────────────────────

    // Every command the gate calls plannable is one the operation binder binds from its canonical operation; a command only a legacy route
    // sends (the install scripts among them) is not, and an agent is refused it outright instead of being told to plan what it cannot.
    [Fact]
    public void EveryCommandTheGateCallsPlannable_IsBoundByTheBinder()
    {
        using var scope = _fixture.Services.CreateScope();
        var plannable = scope.ServiceProvider.GetRequiredService<Squid.Core.Services.Plans.IPlannableOperations>();
        var operations = scope.ServiceProvider.GetRequiredService<Squid.Api.Plans.CanonicalOperations>();
        var binder = scope.ServiceProvider.GetRequiredService<Squid.Core.Services.Plans.IOperationBinder>();
        var commands = typeof(Squid.Message.Attributes.MessageSummaryAttribute).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(Mediator.Net.Contracts.ICommand).IsAssignableFrom(t)).ToList();
        var unbindable = new List<string>();

        foreach (var command in commands.Where(c => plannable.WhyNotPlannable(c) == null))
        {
            var operation = operations.BindableFrom(command);

            // A route value is an int or a Guid id; whichever the message takes binds.
            var failures = new[] { JsonSerializer.SerializeToElement(1), JsonSerializer.SerializeToElement(Guid.NewGuid()) }.Select(value => TryBind(binder, operation, value)).ToList();

            if (failures.All(f => f != null)) unbindable.Add($"{command.Name}: {failures[0]}");
        }

        unbindable.ShouldBeEmpty();
        commands.Count(c => plannable.WhyNotPlannable(c) == null).ShouldBeGreaterThan(50, "the catalog must see the canonical route table");
        plannable.WhyNotPlannable(typeof(Squid.Message.Commands.Machine.GenerateTentacleInstallScriptCommand)).ShouldNotBeNull();
        plannable.WhyNotPlannable(typeof(Squid.Message.Commands.Machine.GenerateKubernetesAgentInstallScriptCommand)).ShouldNotBeNull();
    }

    [Fact]
    public async Task AnAgentAskingForAnInstallScript_IsRefused403_NeverToldToPlanIt()
    {
        var script = await SendAsync(Caller.AiAgentKey, HttpMethod.Post, "/api/machines/generate-tentacle-install-script", new { machineName = $"m-{Guid.NewGuid():N}", serverUrl = "https://squid.example" }, key: $"k-{Guid.NewGuid():N}");

        script.Body!["code"]!.GetValue<int>().ShouldBe(403, script.Raw);
        script.Body["errorKind"]!.GetValue<string>().ShouldBe("NotAvailableToAiAgents");
        script.Raw.ShouldNotContain("apiKey", Case.Insensitive);
    }

    // ── OpenAPI ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheCanonicalDocument_TellsAnAgentWhatEachCommandNeeds_AndDocuments428()
    {
        var document = OpenApiHttp.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Canonical)).Document;
        var update = document.Paths["/api/v2/environments/{id}"].Operations[Microsoft.OpenApi.Models.OperationType.Put];
        var read = document.Paths["/api/v2/environments/{id}"].Operations[Microsoft.OpenApi.Models.OperationType.Get];

        update.Extensions.ShouldContainKey(AiAgentFilter.Extension);
        ((Microsoft.OpenApi.Any.OpenApiString)((Microsoft.OpenApi.Any.OpenApiObject)update.Extensions[AiAgentFilter.Extension])["planRequired"]).Value.ShouldBe(AiAgentFilter.PlanBySpacePolicy);
        update.Responses.ShouldContainKey("428");
        read.Extensions.ShouldContainKey(AiAgentFilter.Extension);
        read.Responses.ShouldNotContainKey("428");
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private sealed record Plan(string Token, int Risk, bool RequiresConfirmation);

    private static object Rename(string reference, int id, string name) => new { @ref = reference, operationId = "Environment_UpdateEnvironment", routeValues = new { id }, body = new { name, slug = name } };

    private async Task<Plan> PlanAsync(Caller caller, object[] operations)
    {
        var plan = await SendAsync(caller, HttpMethod.Post, "/api/v2/plans", new { operations });

        plan.Status.ShouldBe(HttpStatusCode.OK, plan.Raw);

        return new Plan(plan.Data!["token"]?.GetValue<string>() ?? throw new InvalidOperationException($"The preview issued no token: {plan.Raw}"), plan.Data["risk"]!.GetValue<int>(), plan.Data["requiresConfirmation"]!.GetValue<bool>());
    }

    private Task<RoutingAnswer> ApplyAsync(Caller caller, object[] operations, string token, string confirmedPlanId = null, string confirmationMethod = null) => SendAsync(caller, HttpMethod.Post, "/api/v2/plans/apply", new { operations, token, confirmedPlanId, confirmationMethod });

    private async Task<int> CreateEnvironmentAsync(string name)
    {
        var created = await SendAsync(Caller.Jwt, HttpMethod.Post, Environments, new { name, slug = name });

        created.Status.ShouldBe(HttpStatusCode.Created, created.Raw);

        return created.Data!["environment"]?["id"]?.GetValue<int>() ?? created.Data["id"]!.GetValue<int>();
    }

    private async Task ProtectAsync(int id) => (await SendAsync(Caller.Jwt, HttpMethod.Put, $"{Environments}/{id}/protection", new { isProtected = true })).Status.ShouldBe(HttpStatusCode.OK);

    private async Task<RoutingAnswer> SetPolicyAsync(int access, int mediumMode)
    {
        // A system administrator is no member of the space, so it names the space in the body instead of X-Space-Id.
        var set = await Send(_administrator.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = access, mediumRiskMode = mediumMode }, null, spaceHeader: false);

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);

        return set;
    }

    private Task<RoutingAnswer> SendAsync(Caller caller, HttpMethod method, string path, object body = null, string key = null) => caller switch
    {
        Caller.Jwt => Send(_owner.Jwt, null, method, path, body, key),
        Caller.UserKey => Send(null, _owner.ApiKey, method, path, body, key),
        _ => Send(null, _agent.ApiKey, method, path, body, key)
    };

    private async Task<RoutingAnswer> Send(string jwt, string apiKey, HttpMethod method, string path, object body, string key, bool spaceHeader = true)
    {
        using var request = new HttpRequestMessage(method, path);

        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (jwt != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        if (apiKey != null) request.Headers.Add("X-API-KEY", apiKey);
        if (key != null) request.Headers.TryAddWithoutValidation("Idempotency-Key", key);

        if (spaceHeader) request.Headers.Add("X-Space-Id", "1");

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        var created = await Send(jwt, null, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"risk gate e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }, null, spaceHeader: false);

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    private async Task<(int Id, string Key)> CreateOwnersAgentKeyAsync()
    {
        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"risk gate e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return (created.Data!["id"]!.GetValue<int>(), created.Data["apiKey"]!.GetValue<string>());
    }

    // ── Database ────────────────────────────────────────────────────────────

    private static string TryBind(Squid.Core.Services.Plans.IOperationBinder binder, Squid.Api.Plans.CanonicalOperation operation, JsonElement value)
    {
        try
        {
            binder.Bind(new Squid.Message.Models.Plans.PlanOperationDto { Ref = "x", OperationId = operation.OperationId, RouteValues = operation.RouteParameters.ToDictionary(p => p, _ => value), Body = JsonSerializer.SerializeToElement(new { }) });

            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private async Task<int> InsertTaskAsync()
    {
        var task = new Squid.Core.Persistence.Entities.Deployments.ServerTask { Name = "risk-gate-e2e-task", Description = "", ErrorMessage = "", ConcurrencyTag = "", State = "Executing", JSON = "{}", BusinessProcessState = "", ServerTaskType = "Deploy", JobId = "", DataVersion = Array.Empty<byte>(), SpaceId = 1 };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(task);
            await unitOfWork.SaveChangesAsync();
        });

        return task.Id;
    }

    private async Task<string> NameOfAsync(int id) => await ScalarAsync($"SELECT name FROM environment WHERE id = {id}");

    // Keys this test's caller (the owner, by any credential) reserved for its own calls; the class's other tests use callers of their own.
    private async Task<long> KeysReservedAsync() => long.Parse(await ScalarAsync($"SELECT count(*)::text FROM idempotency_record WHERE message_type NOT LIKE 'squid:%' AND user_id = (SELECT user_account_id FROM user_account_api_key WHERE id = {_agentKeyId})"));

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
