using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents.Contract;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Security;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Authentication;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: the production API host (API-key and JWT authentication, canonical routes, the whole Mediator pipe with the agent gate,
/// idempotency and the reveal step, MVC's own JSON output with the agents' masking filter) on a TestServer over a real, isolated Postgres
/// database. API key creation is unavailable. The remaining checks cover secret masking for other supported
/// operations and verify that enrollment tickets remain usable while bootstrap install-script routes stay closed.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class AgentSecretMaskingE2ETests : IClassFixture<ApiHostE2EFixture<AgentSecretMaskingE2ETests>>
{
    private const string Password = "123456";

    private readonly ApiHostE2EFixture<AgentSecretMaskingE2ETests> _fixture;

    public AgentSecretMaskingE2ETests(ApiHostE2EFixture<AgentSecretMaskingE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public void ApiKeyOperations_AllowListingAndRevocationButNotCreation()
    {
        var operations = _fixture.Services.GetRequiredService<IOperationCatalog>().Operations
            .Select(o => (o.Operation.HttpMethod, o.Operation.Path)).ToHashSet();

        operations.ShouldContain(("GET", "/api/v2/api-keys"));
        foreach (var owner in new[] { "me", "{userId}" })
        {
            var path = $"/api/v2/users/{owner}/api-keys";
            operations.ShouldContain(("GET", path));
            operations.ShouldContain(("DELETE", path + "/{id}"));
            operations.ShouldNotContain(("POST", path));
        }
    }

    // ── Enrollment commands are delivered, a bootstrap script never is ──────

    // The enrollment ticket and its install commands are the agent's to run or hand over ([DeliveredToCaller]); the legacy install script carries
    // the shared bootstrap key: its content is masked in any answer to an agent, and the agent is refused the call before any answer exists.
    [Fact]
    public async Task AnAgent_GetsTheEnrollmentTicketsInstallCommandsUnmasked_NeverTheBootstrapInstallScript()
    {
        var person = await CreateAdministratorAsync();
        var agentKey = await RawKeyAsync(person, ApiKeyKind.AiAgent);
        var spaceId = await DefaultSpaceIdAsync();
        var world = await Squid.E2ETests.Routing.DeliverySeed.CreateAsync(_fixture, $"masking-enroll-{Guid.NewGuid():N}", spaceId);

        var applied = await ApplyAsync(agentKey, new JsonObject { ["ref"] = "enroll", ["operationId"] = "Machine_CreateTargetEnrollmentTicket", ["body"] = new JsonObject { ["spaceId"] = spaceId, ["kind"] = "KubernetesAgent", ["environmentIds"] = new JsonArray(world.EnvironmentId), ["roles"] = new JsonArray("k8s"), ["serverUrl"] = "https://squid.example", ["serverCommsUrl"] = "https://squid.example:10943" } });
        var ticket = applied["data"]?["operations"]?[0]?["data"] ?? throw new InvalidOperationException(applied.ToJsonString());
        var raw = ticket["ticket"]!.GetValue<string>();

        raw.ShouldNotBe(EndpointSecretFields.MaskedValue, "the ticket is delivered to the agent");
        ticket["installCommands"]!.AsArray().ShouldNotBeEmpty();
        ticket["installCommands"]!.AsArray().ShouldAllBe(c => c!["content"]!.GetValue<string>() != EndpointSecretFields.MaskedValue);
        ticket["installCommands"]!.AsArray().ShouldContain(c => c!["content"]!.GetValue<string>().Contains(raw), "the agent runs the command, or hands it to the person, as it is");

        var request = new ApiCall(HttpMethod.Post, "/api/machines/generate-tentacle-install-script") { ApiKey = agentKey, SpaceId = spaceId, Body = new { machineName = $"m-{Guid.NewGuid():N}", serverUrl = "https://squid.example" } };
        using var script = await _fixture.Client.SendAsync(request.ToRequest());
        var scriptBody = await script.Content.ReadAsStringAsync();

        script.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed, scriptBody);
        scriptBody.ShouldNotContain("content", Case.Insensitive);
        new Squid.Message.Commands.Machine.TentacleInstallScript { Content = "bootstrap-key-script" }.ShouldSatisfyAllConditions(s => System.Text.Json.JsonSerializer.Serialize(s, AgentOptions).ShouldNotContain("bootstrap-key-script", customMessage: "were one ever answered to an agent, the bootstrap script would be masked"));
    }

    private static readonly System.Text.Json.JsonSerializerOptions AgentOptions = Squid.Api.AiAgents.AgentAnswerMaskingFilter.ForAgents(new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

    // ── What an agent read, sent back, keeps the stored secret ──────────────

    [Fact]
    public async Task AnAgentSendingBackAVariableSetItRead_KeepsTheSensitiveValue()
    {
        var person = await CreateAdministratorAsync();
        var agentKey = await RawKeyAsync(person, ApiKeyKind.AiAgent);
        var spaceId = await DefaultSpaceIdAsync();
        var world = await Squid.E2ETests.Routing.DeliverySeed.CreateAsync(_fixture, $"masking-vars-{Guid.NewGuid():N}", spaceId);
        var setId = await _fixture.Run<SquidDbContext, int>(db => db.Set<Squid.Core.Persistence.Entities.Deployments.Project>().Where(p => p.Id == world.ProjectId).Select(p => p.VariableSetId).SingleAsync());
        var secret = $"db-{Guid.NewGuid():N}";

        var saved = await SendAsync(HttpMethod.Put, $"/api/v2/variable-sets/{setId}", jwt: person.Jwt, body: new JsonObject { ["name"] = "vars", ["ownerId"] = world.ProjectId, ["ownerType"] = 1, ["spaceId"] = spaceId, ["variables"] = new JsonArray(new JsonObject { ["name"] = "DbPassword", ["value"] = secret, ["isSensitive"] = true }) }, spaceId: spaceId);

        saved.Status.ShouldBe(HttpStatusCode.OK, saved.Raw);

        var read = await SendAsync(HttpMethod.Get, $"/api/v2/variable-sets/{setId}", apiKey: agentKey, spaceId: spaceId);
        var set = read.Body["data"]!["variableSet"]!;
        var variables = new JsonArray(set["variables"]!.AsArray().Select(v => (JsonNode)new JsonObject { ["name"] = v!["name"]!.DeepClone(), ["value"] = v["value"]!.DeepClone(), ["isSensitive"] = v["isSensitive"]!.DeepClone() }).Append(new JsonObject { ["name"] = "Added", ["value"] = "plain" }).ToArray());

        read.Raw.ShouldNotContain(secret);

        var body = new JsonObject { ["name"] = set["name"]!.DeepClone(), ["ownerId"] = world.ProjectId, ["ownerType"] = 1, ["spaceId"] = spaceId, ["version"] = set["version"]?.DeepClone(), ["variables"] = variables };
        var applied = await ApplyAsync(agentKey, new JsonObject { ["ref"] = "vars", ["operationId"] = "VariableSet_UpdateVariableSet", ["routeValues"] = new JsonObject { ["id"] = setId }, ["body"] = body });

        (applied["data"]?["status"]?.GetValue<int>()).ShouldBe(1, applied.ToJsonString());
        var stored = await ScalarAsync($"SELECT value FROM variable WHERE variable_set_id = {setId} AND name = 'DbPassword'");

        (await _fixture.Run<IVariableEncryptionService, string>(e => e.DecryptAsync(stored, setId))).ShouldBe(secret, "the mask an agent sent back keeps the stored value");
    }

    [Fact]
    public async Task AnAgentSendingBackAnAccountWithTheMask_KeepsThePassword()
    {
        var person = await CreateAdministratorAsync();
        var agentKey = await RawKeyAsync(person, ApiKeyKind.AiAgent);
        var spaceId = await DefaultSpaceIdAsync();
        var name = $"masking-acct-{Guid.NewGuid():N}";
        var password = $"acct-{Guid.NewGuid():N}";

        var created = await SendAsync(HttpMethod.Post, "/api/v2/deployment-accounts", jwt: person.Jwt, body: new JsonObject { ["spaceId"] = spaceId, ["name"] = name, ["accountType"] = 1, ["credentials"] = new JsonObject { ["username"] = "deploy", ["password"] = password }, ["environmentIds"] = new JsonArray() }, spaceId: spaceId);
        created.Status.ShouldBe(HttpStatusCode.Created, created.Raw);

        var id = created.Body["data"]?["deploymentAccount"]?["id"]?.GetValue<int>() ?? throw new InvalidOperationException(created.Raw);

        foreach (var mask in new[] { "********", "***SENSITIVE***" })
        {
            var applied = await ApplyAsync(agentKey, new JsonObject { ["ref"] = "acct", ["operationId"] = "DeploymentAccount_UpdateDeploymentAccount", ["routeValues"] = new JsonObject { ["id"] = id }, ["body"] = new JsonObject { ["id"] = id, ["spaceId"] = spaceId, ["name"] = name, ["accountType"] = 1, ["credentials"] = new JsonObject { ["username"] = "deploy2", ["password"] = mask }, ["environmentIds"] = new JsonArray() } });

            (applied["data"]?["status"]?.GetValue<int>()).ShouldBe(1, applied.ToJsonString());

            var stored = await _fixture.Run<Squid.Core.Services.Deployments.Account.IDeploymentAccountDataProvider, string>(async accounts => (await accounts.GetAccountByIdAsync(id)).Credentials);

            stored.ShouldContain(password, customMessage: $"the mask {mask} an agent sent back keeps the stored password");
            stored.ShouldContain("deploy2");
        }
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private sealed record Person(string Jwt);

    private sealed record Sent(HttpStatusCode Status, JsonNode Body, string Raw);

    private async Task<JsonNode> SendAsAgentAsync(string agentKey, string path, JsonObject body)
    {
        using var response = await _fixture.Client.SendAsync(new ApiCall(HttpMethod.Post, path) { ApiKey = agentKey, SpaceId = await DefaultSpaceIdAsync(), Body = body }.ToRequest());

        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    // Previews one operation as the agent and applies the plan it is given; a High one again with the person's confirmation.
    private async Task<JsonNode> ApplyAsync(string agentKey, JsonObject operation)
    {
        var plan = await SendAsAgentAsync(agentKey, "/api/v2/plans", new JsonObject { ["operations"] = new JsonArray(operation.DeepClone()) });
        var token = plan["data"]?["token"]?.GetValue<string>() ?? throw new InvalidOperationException($"no token: {plan.ToJsonString()}");

        var applied = await SendAsAgentAsync(agentKey, "/api/v2/plans/apply", new JsonObject { ["operations"] = new JsonArray(operation.DeepClone()), ["token"] = token });

        if (applied["errorKind"]?.GetValue<string>() != "ConfirmationRequired") return applied;

        return await SendAsAgentAsync(agentKey, "/api/v2/plans/apply", new JsonObject { ["operations"] = new JsonArray(operation.DeepClone()), ["token"] = token, ["confirmedPlanId"] = applied["data"]!["planId"]!.GetValue<string>(), ["confirmationMethod"] = "harness-prompt" });
    }

    private async Task<Sent> SendAsync(HttpMethod method, string path, string jwt = null, string apiKey = null, JsonObject body = null, int? spaceId = null)
    {
        using var response = await _fixture.Client.SendAsync(new ApiCall(method, path) { Jwt = jwt, ApiKey = apiKey, Body = body, SpaceId = spaceId }.ToRequest());
        var raw = await response.Content.ReadAsStringAsync();

        return new Sent(response.StatusCode, JsonNode.Parse(raw), raw);
    }

    private async Task<string> RawKeyAsync(Person person, ApiKeyKind kind)
    {
        return (await _fixture.CreateApiKeyAsync(person.Jwt, $"masking e2e {Guid.NewGuid():N}", kind)).ApiKey;
    }

    /// <summary>A fresh user in the seeded administrators team (Space Owner of the default space), with a JWT.</summary>
    private async Task<Person> CreateAdministratorAsync()
    {
        var userName = $"masking-{Guid.NewGuid():N}";
        var user = await _fixture.CreateUserAsync(userName, Password);

        await _fixture.Run<ITeamDataProvider>(teams => JoinAdministratorsAsync(teams, user.UserAccount.Id));

        return new Person((await _fixture.LoginAsync(userName, Password)).AccessToken);
    }

    private static async Task JoinAdministratorsAsync(ITeamDataProvider teams, int userId)
    {
        var administrators = (await teams.GetAllBySpaceAsync(0)).Single(t => t.Name == BuiltInTeamNames.Administrators);

        await teams.AddMemberAsync(new Squid.Core.Persistence.Entities.Account.TeamMember { TeamId = administrators.Id, UserId = userId });
    }

    private Task<int> DefaultSpaceIdAsync() => _fixture.Run<IRepository, int>(async repository => (await repository.FirstOrDefaultAsync<Space>(s => s.IsDefault)).Id);

    private Task<string> ScalarAsync(string sql) => _fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });
}
