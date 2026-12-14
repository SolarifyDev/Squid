using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Security;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: secret step properties over HTTP through the production API host (JWT and API-key authentication, canonical and legacy
/// routes, the Mediator pipe, the plan service with secret slots) on a TestServer over a real, isolated Postgres database. A person's UI round
/// trip (read the step, send it back) keeps the stored IIS password and a Kubernetes Secret's data value by value; an AI agent puts an IIS
/// application pool password in through a slot the person fills, never in clear; no read (step, steps, process, legacy or canonical) and no
/// stored audit or idempotency row ever holds the value, while the database holds it encrypted.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class SecretStepPropertiesE2ETests : IClassFixture<ApiHostE2EFixture<SecretStepPropertiesE2ETests>>, IAsyncLifetime
{
    private const string Pool = "Squid.Action.IISWebSite.ApplicationPoolPassword";
    private const string SecretValues = "Squid.Action.KubernetesContainers.SecretValues";
    private const string Mask = SecretActionProperties.MaskedValue;

    private readonly ApiHostE2EFixture<SecretStepPropertiesE2ETests> _fixture;
    private readonly List<string> _answers = [];

    private RoutingCaller _owner;
    private RoutingCaller _agent;
    private PinnedProject _project;

    public SecretStepPropertiesE2ETests(ApiHostE2EFixture<SecretStepPropertiesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    private string Steps => $"/api/v2/deployment-processes/{_project.ProcessId}/steps";

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _agent = _owner with { ApiKey = await CreateAgentKeyAsync() };
        _project = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"secret-props-{Guid.NewGuid():N}");

        var administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        var policy = await new RoutingCaller(administrator.Jwt, administrator.ApiKey).SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, "/api/v2/spaces/agent-policy", new { spaceId = 1, agentAccess = 1, mediumRiskMode = 1 }, spaceId: null);

        policy.Status.ShouldBe(HttpStatusCode.OK, policy.Raw);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── A person's UI round trip ────────────────────────────────────────────

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task UiRoundTrip_ReadAndSentBack_KeepsThePassword_ANewOneReplacesIt_AndNoReadShowsIt(Credential credential)
    {
        var password = $"pool-{Guid.NewGuid():N}";
        var created = await SendAsync(credential, HttpMethod.Post, Steps, new { step = IisStep(password) });
        var id = created.Data!["id"]!.GetValue<int>();

        created.Status.ShouldBe(HttpStatusCode.Created, created.Raw);
        Value(created.Data, Pool).ShouldBe(Mask);

        var read = await SendAsync(credential, HttpMethod.Get, $"{Steps}/{id}");
        var sentBack = await SendAsync(credential, HttpMethod.Put, $"{Steps}/{id}", new { step = read.Data });

        sentBack.Status.ShouldBe(HttpStatusCode.OK, sentBack.Raw);
        (await PlainAsync(id, Pool)).ShouldBe(password, "the mask sent back keeps the stored password");
        (await StoredAsync(id, Pool)).ShouldStartWith("SQUID_ENCRYPTED");

        var legacyRead = await SendAsync(credential, HttpMethod.Get, $"/api/deployment-steps/detail/{id}");
        var legacySentBack = await SendAsync(credential, HttpMethod.Post, "/api/deployment-steps/update", new { id, step = legacyRead.Data });

        legacySentBack.Status.ShouldBe(HttpStatusCode.OK, legacySentBack.Raw);
        (await PlainAsync(id, Pool)).ShouldBe(password, "the legacy route keeps it the same way");

        await ReadsNeverShowAsync(credential, password);

        var changed = read.Data!.DeepClone();
        SetValue(changed, Pool, "replaced-pw");

        (await SendAsync(credential, HttpMethod.Put, $"{Steps}/{id}", new { step = changed })).Status.ShouldBe(HttpStatusCode.OK);
        (await PlainAsync(id, Pool)).ShouldBe("replaced-pw");
    }

    [Fact]
    public async Task UiRoundTrip_AKubernetesSecretsData_ShowsItsNames_AndKeepsEachMaskedValue()
    {
        var created = await SendAsync(Credential.Jwt, HttpMethod.Post, Steps, new { step = Step("k8s-secret", Action("Squid.KubernetesDeploySecret", ("Squid.Action.KubernetesContainers.SecretName", "app"), (SecretValues, "{\"API_TOKEN\":\"t-secret-1\",\"DB\":\"d-secret-1\"}"))) });
        var id = created.Data!["id"]!.GetValue<int>();
        var read = await SendAsync(Credential.Jwt, HttpMethod.Get, $"{Steps}/{id}");

        Value(read.Data, SecretValues).ShouldBe("{\"API_TOKEN\":\"********\",\"DB\":\"********\"}");

        // SquidWeb's editor parses the map, lets the person change one value, and sends it back as [{Key, Value}].
        var edited = read.Data!.DeepClone();
        SetValue(edited, SecretValues, "[{\"Key\":\"API_TOKEN\",\"Value\":\"********\"},{\"Key\":\"DB\",\"Value\":\"d-secret-2\"}]");

        (await SendAsync(Credential.Jwt, HttpMethod.Put, $"{Steps}/{id}", new { step = edited })).Status.ShouldBe(HttpStatusCode.OK);
        (await PlainAsync(id, SecretValues)).ShouldBe("[{\"Key\":\"API_TOKEN\",\"Value\":\"t-secret-1\"},{\"Key\":\"DB\",\"Value\":\"d-secret-2\"}]");
        _answers.ShouldAllBe(a => !a.Contains("t-secret-1") && !a.Contains("d-secret-"));
    }

    // ── An AI agent's plan ──────────────────────────────────────────────────

    [Fact]
    public async Task AgentRoundTrip_AStepItReadAndSendsBackThroughAPlan_KeepsThePassword_AndItNeverSeesIt()
    {
        var password = $"pool-{Guid.NewGuid():N}";
        var created = await SendAsync(Credential.Jwt, HttpMethod.Post, Steps, new { step = IisStep(password) });
        var id = created.Data!["id"]!.GetValue<int>();
        var read = Record(await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, $"{Steps}/{id}"));

        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        Value(read.Data, Pool).ShouldBe(Mask);

        var operations = new[] { new { @ref = "iis", operationId = "DeploymentStep_UpdateDeploymentStep", routeValues = new { processId = _project.ProcessId, id }, body = new JsonObject { ["step"] = read.Data!.DeepClone() } } };
        var ready = await PlanAsync(operations);
        var applied = Record(await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, "/api/v2/plans/apply", new { operations, token = ready.Data!["token"]?.GetValue<string>() }));

        applied.Data!["status"]!.GetValue<int>().ShouldBe(1, applied.Raw + ready.Raw);
        (await PlainAsync(id, Pool)).ShouldBe(password, "the mask the agent sent back keeps the stored password");
        _answers.ShouldAllBe(a => !a.Contains(password));
    }

    [Fact]
    public async Task AgentPlan_PutsTheIisPoolPasswordInThroughASlotThePersonFills_AndNothingEverShowsIt()
    {
        var password = $"agent-pool-{Guid.NewGuid():N}";

        var asked = await PlanAsync(CreateIis(new JsonObject { ["$secret"] = "new", ["label"] = "IIS pool password" }));
        var needed = asked.Data!["secretsNeeded"]!.AsArray().ShouldHaveSingleItem()!;
        var slotId = needed["slotId"]!.GetValue<string>();

        needed["path"]!.GetValue<string>().ShouldBe("/operations/0/body/step/actions/0/properties/5/propertyValue", asked.Raw);
        asked.Data["token"].ShouldBeNull();

        var filled = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"/api/v2/secret-slots/{slotId}/value", new { value = password });

        filled.Status.ShouldBe(HttpStatusCode.OK, filled.Raw);

        var operations = new[] { CreateIis(new JsonObject { ["$secret"] = slotId }) };
        var ready = await PlanAsync(operations);

        ready.Data!["token"].ShouldNotBeNull(ready.Raw);

        var applied = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, "/api/v2/plans/apply", new { operations, token = ready.Data!["token"]!.GetValue<string>() });

        Record(ready, applied);
        applied.Status.ShouldBe(HttpStatusCode.OK, applied.Raw);
        applied.Data!["status"]!.GetValue<int>().ShouldBe(1, applied.Raw);

        var id = applied.Data["operations"]![0]!["data"]!["id"]!.GetValue<int>();

        (await PlainAsync(id, Pool)).ShouldBe(password);
        (await StoredAsync(id, Pool)).ShouldStartWith("SQUID_ENCRYPTED");

        await ReadsNeverShowAsync(Credential.ApiKey, password);
        (await ScalarAsync($"SELECT count(*)::text FROM event e WHERE position('{password}' in e::text) > 0")).ShouldBe("0");
        (await ScalarAsync($"SELECT count(*)::text FROM idempotency_record r WHERE position('{password}' in r::text) > 0")).ShouldBe("0");
    }

    // A slot is a row and a link that invites a person to type a real secret: not for a plan an agent can never apply in a ReadOnly space.
    [Fact]
    public async Task AgentPlan_AskingForASecret_InAReadOnlySpace_OpensNoSlot_AndSaysWhy()
    {
        var before = await ScalarAsync("SELECT count(*)::text FROM secret_slot");

        await SetAgentAccessAsync(2);

        try
        {
            var preview = await PlanAsync(CreateIis(new JsonObject { ["$secret"] = "new", ["label"] = "IIS pool password" }));
            var blockers = preview.Data!["operations"]![0]!["blockers"]!.AsArray();

            preview.Data["secretsNeeded"]!.AsArray().ShouldBeEmpty(preview.Raw);
            preview.Data["token"].ShouldBeNull();
            blockers.Any(b => b!["code"]!.GetValue<string>() == "AiAgentWritesDisabled" && b["field"]!.GetValue<string>().EndsWith("/propertyValue")).ShouldBeTrue(preview.Raw);
            (await ScalarAsync("SELECT count(*)::text FROM secret_slot")).ShouldBe(before);
        }
        finally
        {
            await SetAgentAccessAsync(1);
        }
    }

    private Task<string> SetAgentAccessAsync(int access) => ScalarAsync($"UPDATE space_agent_policy SET agent_access = {access} WHERE space_id = 1 RETURNING space_id::text");

    [Theory]
    [InlineData("written-out-pw", true)]
    [InlineData("#{IisPoolPassword}", false)]
    public async Task AgentPlan_APasswordWrittenOut_IsRefused_AVariableReferenceIsNot(string value, bool refused)
    {
        var preview = await PlanAsync(CreateIis(JsonValue.Create(value)));
        var codes = preview.Data!["operations"]![0]!["blockers"]!.AsArray().Select(b => b!["code"]!.GetValue<string>()).ToList();

        codes.Contains("SecretInPlainArgument").ShouldBe(refused, preview.Raw);
        if (refused) preview.Raw.ShouldNotContain(value);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private async Task ReadsNeverShowAsync(Credential credential, string password)
    {
        var reads = new[] { Steps, $"/api/deployment-steps/list?processId={_project.ProcessId}&pageIndex=1&pageSize=100", $"/api/v2/deployment-processes/{_project.ProcessId}", $"/api/deployment-processes/detail/{_project.ProcessId}", $"/api/v2/deployment-processes?projectId={_project.ProjectId}&take=500", $"/api/deployment-processes/list?projectId={_project.ProjectId}&spaceId=1&pageIndex=1&pageSize=500" };

        foreach (var path in reads)
        {
            var answer = await SendAsync(credential, HttpMethod.Get, path);

            answer.Status.ShouldBe(HttpStatusCode.OK, $"{path}: {answer.Raw}");
        }

        _answers.ShouldNotBeEmpty();
        _answers.ShouldAllBe(a => !a.Contains(password), "no answer ever holds a secret step property's value");
    }

    // The same step each time it is previewed, but for the password: a slot is bound to the rest of the operation as it was asked for.
    private object CreateIis(JsonNode password, string name = "agent-iis")
    {
        var step = System.Text.Json.JsonSerializer.SerializeToNode(IisStep("placeholder", name))!;

        step["actions"]![0]!["properties"]![5]!["propertyValue"] = password?.DeepClone();

        return new { @ref = "iis", operationId = "DeploymentStep_CreateDeploymentStep", routeValues = new { processId = _project.ProcessId }, body = new JsonObject { ["step"] = step } };
    }

    private static object IisStep(string password, string name = null) => Step(name ?? $"iis-{Guid.NewGuid():N}", Action("Squid.DeployToIISWebSite", ("Squid.Action.IISWebSite.CreateOrUpdateWebSite", "True"), ("Squid.Action.IISWebSite.WebSiteName", "Orders"), ("Squid.Action.IISWebSite.ApplicationPoolName", "Orders"), ("Squid.Action.IISWebSite.ApplicationPoolIdentityType", "SpecificUser"), ("Squid.Action.IISWebSite.ApplicationPoolUsername", @".\orders"), (Pool, password), ("Squid.Action.IISWebSite.ApplicationPoolFrameworkVersion", "v4.0"), ("Squid.Action.IISWebSite.EnableAnonymousAuthentication", "True"), ("Squid.Action.IISWebSite.EnableBasicAuthentication", "False"), ("Squid.Action.IISWebSite.EnableWindowsAuthentication", "False")));

    private static object Step(string name, params object[] actions) => new { name, stepType = "Action", condition = "Success", startTrigger = "StartAfterPrevious", packageRequirement = "LetSquidDecide", properties = new[] { new { propertyName = "Squid.Action.TargetRoles", propertyValue = "web" } }, actions };

    private static object Action(string actionType, params (string Key, string Value)[] properties) => new { name = $"{actionType}-action", actionType, properties = properties.Select(p => new { propertyName = p.Key, propertyValue = p.Value }).ToArray() };

    private static string Value(JsonNode step, string key) => step!["actions"]![0]!["properties"]!.AsArray().Single(p => p!["propertyName"]!.GetValue<string>() == key)!["propertyValue"]!.GetValue<string>();

    private static void SetValue(JsonNode step, string key, string value) => step["actions"]![0]!["properties"]!.AsArray().Single(p => p!["propertyName"]!.GetValue<string>() == key)!["propertyValue"] = value;

    private async Task<RoutingAnswer> SendAsync(Credential credential, HttpMethod method, string path, object body = null) => Record(await _owner.SendAsync(_fixture.Client, credential, method, path, body));

    private async Task<RoutingAnswer> PlanAsync(params object[] operations) => Record(await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, "/api/v2/plans", new { operations }));

    private RoutingAnswer Record(RoutingAnswer answer, RoutingAnswer also = null)
    {
        _answers.Add(answer.Raw);

        if (also != null) _answers.Add(also.Raw);

        return answer;
    }

    private async Task<string> CreateAgentKeyAsync()
    {
        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"secret props e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    // ── Database ────────────────────────────────────────────────────────────

    private Task<string> StoredAsync(int stepId, string key) => ScalarAsync($"SELECT p.property_value FROM deployment_action_property p JOIN deployment_action a ON a.id = p.action_id WHERE a.step_id = {stepId} AND p.property_name = '{key}'");

    private async Task<string> PlainAsync(int stepId, string key)
    {
        var stored = await StoredAsync(stepId, key);

        return await _fixture.Run<IAtRestSecretProtector, string>(protector => Task.FromResult(protector.Unprotect(stored, SecretActionProperties.KdfScope)));
    }

    private Task<string> ScalarAsync(string sql) => _fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });
}
