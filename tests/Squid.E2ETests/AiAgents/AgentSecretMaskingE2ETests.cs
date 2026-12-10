using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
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
/// database. The representative answer with a secret is a new API key: a person creating one gets the raw key as before; an AI agent minting one
/// through a confirmed plan gets it masked plus a link, and only the person, signed in, views it there, once. The plan token (delivered to the
/// caller) still reaches the agent, or it could not have applied. Every check reads the HTTP answers and the database.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class AgentSecretMaskingE2ETests : IClassFixture<ApiHostE2EFixture<AgentSecretMaskingE2ETests>>
{
    private const string Password = "123456";

    private static readonly Regex RevealLink = new(@"/secrets/(?<id>[A-Za-z0-9_\-]+)$");

    private readonly ApiHostE2EFixture<AgentSecretMaskingE2ETests> _fixture;

    public AgentSecretMaskingE2ETests(ApiHostE2EFixture<AgentSecretMaskingE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task APerson_CreatingAKey_GetsTheRawKey_AsBefore_AndNoLink()
    {
        var person = await CreateAdministratorAsync();

        var created = await SendAsync(HttpMethod.Post, "/api/v2/users/me/api-keys", jwt: person.Jwt, body: new JsonObject { ["purpose"] = $"masking e2e {Guid.NewGuid():N}" });
        var raw = created.Body["data"]!["apiKey"]!.GetValue<string>();

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);
        raw.ShouldNotBe(EndpointSecretFields.MaskedValue);
        created.Body["data"]!.AsObject().ContainsKey("revealUrl").ShouldBeFalse("a person's answer keeps its shape");
        (await SendAsync(HttpMethod.Get, "/api/v2/users/me/api-keys", apiKey: raw)).Status.ShouldBe(HttpStatusCode.OK, "the key a person got works");
    }

    [Fact]
    public async Task AnAgent_MintingAKey_GetsItMasked_WithALink_ThatOnlyThePersonSignedIn_Reveals_Once()
    {
        var person = await CreateAdministratorAsync();
        var agentKey = await RawKeyAsync(person, ApiKeyKind.AiAgent);
        var userKey = await RawKeyAsync(person, ApiKeyKind.User);

        var applied = await MintThroughAConfirmedPlanAsync(agentKey, person.UserId);
        var minted = applied["data"]!["operations"]![0]!["data"]!;
        var link = RevealLink.Match(minted["revealUrl"]!.GetValue<string>());

        minted["apiKey"]!.GetValue<string>().ShouldBe(EndpointSecretFields.MaskedValue, "an AI agent never gets the raw key");
        link.Success.ShouldBeTrue(minted.ToJsonString());

        var slotId = link.Groups["id"].Value;
        var byAgent = await SendAsync(HttpMethod.Post, $"/api/v2/secret-slots/{slotId}/reveal", apiKey: agentKey);
        var byOwnKey = await SendAsync(HttpMethod.Post, $"/api/v2/secret-slots/{slotId}/reveal", apiKey: userKey);
        var read = await SendAsync(HttpMethod.Get, $"/api/v2/secret-slots/{slotId}", jwt: person.Jwt);

        (byAgent.Status, byAgent.Body["errorKind"]!.GetValue<string>()).ShouldBe((HttpStatusCode.Forbidden, "HumanOnlyOperation"), byAgent.Raw);
        (byOwnKey.Status, byOwnKey.Body["errorKind"]!.GetValue<string>()).ShouldBe((HttpStatusCode.Forbidden, "InteractiveSessionRequired"), byOwnKey.Raw);
        (read.Body["data"]!["kind"]!.GetValue<int>(), read.Body["data"]!["state"]!.GetValue<int>(), read.Body["data"]!["label"]!.GetValue<string>()).ShouldBe((2, 2, "API key"), read.Raw);
        read.Raw.ShouldNotContain("\"value\"");

        var revealed = await SendAsync(HttpMethod.Post, $"/api/v2/secret-slots/{slotId}/reveal", jwt: person.Jwt);
        var raw = revealed.Body["data"]!["value"]!.GetValue<string>();
        var again = await SendAsync(HttpMethod.Post, $"/api/v2/secret-slots/{slotId}/reveal", jwt: person.Jwt);

        revealed.Status.ShouldBe(HttpStatusCode.OK, revealed.Raw);
        revealed.Body["data"]!["slot"]!["state"]!.GetValue<int>().ShouldBe(3);
        (await SendAsync(HttpMethod.Get, "/api/v2/users/me/api-keys", apiKey: raw)).Status.ShouldBe(HttpStatusCode.OK, "the revealed value is the minted key");
        (again.Status, again.Body["errorKind"]!.GetValue<string>()).ShouldBe((HttpStatusCode.Conflict, "SecretRevealClosed"), again.Raw);
        applied.ToJsonString().ShouldNotContain(raw);
        (await ScalarAsync($"SELECT (encrypted_value IS NULL)::text FROM secret_slot WHERE id = '{slotId}'")).ShouldBe("true", "a shown value is gone");
        (await ScalarAsync($"SELECT count(*)::text FROM idempotency_record r WHERE position('{raw}' in r::text) > 0")).ShouldBe("0");
        (await ScalarAsync($"SELECT count(*)::text FROM event e WHERE position('{raw}' in e::text) > 0")).ShouldBe("0");
        (await ScalarAsync($"SELECT string_agg(category::text, ',' ORDER BY category) FROM event WHERE category IN (31, 32) AND user_id = {person.UserId}")).ShouldBe("31,32", "keeping the value for the person and showing it to them are both audited");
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

        var script = await SendAsync(HttpMethod.Post, "/api/machines/generate-tentacle-install-script", apiKey: agentKey, body: new JsonObject { ["machineName"] = $"m-{Guid.NewGuid():N}", ["serverUrl"] = "https://squid.example" }, spaceId: spaceId);

        script.Body["code"]!.GetValue<int>().ShouldBe(403, script.Raw);
        script.Raw.ShouldNotContain("content", Case.Insensitive);
        new Squid.Message.Commands.Machine.TentacleInstallScript { Content = "bootstrap-key-script" }.ShouldSatisfyAllConditions(s => System.Text.Json.JsonSerializer.Serialize(s, AgentOptions).ShouldNotContain("bootstrap-key-script", customMessage: "were one ever answered to an agent, the bootstrap script would be masked"));
    }

    private static readonly System.Text.Json.JsonSerializerOptions AgentOptions = Squid.Api.AiAgents.AgentAnswerMaskingFilter.ForAgents(new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

    // ── A plan never copies a secret ────────────────────────────────────────

    [Fact]
    public async Task APlanCopyingTheMintedKeyIntoAnotherOperation_IsRefused_AndNothingIsMade()
    {
        var person = await CreateAdministratorAsync();
        var agentKey = await RawKeyAsync(person, ApiKeyKind.AiAgent);
        var purpose = $"minted then copied {Guid.NewGuid():N}";
        var group = $"copied-{Guid.NewGuid():N}";
        var spaceId = await DefaultSpaceIdAsync();
        var operations = new JsonArray(
            new JsonObject { ["ref"] = "mint", ["operationId"] = await CreateUserApiKeyOperationIdAsync(), ["routeValues"] = new JsonObject { ["userId"] = person.UserId }, ["body"] = new JsonObject { ["purpose"] = purpose } },
            new JsonObject { ["ref"] = "copy", ["operationId"] = "ProjectGroup_CreateProjectGroup", ["body"] = new JsonObject { ["projectGroup"] = new JsonObject { ["name"] = group, ["slug"] = group, ["description"] = new JsonObject { ["$ref"] = "mint", ["path"] = "/apiKey" }, ["spaceId"] = spaceId } } });

        var plan = await SendAsAgentAsync(agentKey, "/api/v2/plans", new JsonObject { ["operations"] = operations });

        plan["data"]!["operations"]![1]!["blockers"]!.AsArray().Select(b => b!["code"]!.GetValue<string>()).ShouldContain("SecretReference", plan.ToJsonString());
        plan["data"]!["token"].ShouldBeNull("a plan that would copy a secret is never issued a token");
        (await ScalarAsync($"SELECT count(*)::text FROM user_account_api_key WHERE description = '{purpose}'")).ShouldBe("0");
        (await ScalarAsync($"SELECT count(*)::text FROM project_group WHERE name = '{group}'")).ShouldBe("0");
    }

    // ── Nobody could view it ────────────────────────────────────────────────

    [Fact]
    public async Task AnAgentOfAServiceAccount_CannotMintAKey_ItIsToldWhy_AndNothingIsMade()
    {
        var person = await CreateAdministratorAsync();
        var agentKey = await RawKeyAsync(person, ApiKeyKind.AiAgent);
        var purpose = $"service mint {Guid.NewGuid():N}";

        await _fixture.Run<IRepository>(r => r.ExecuteUpdateAsync<Squid.Core.Persistence.Entities.Account.UserAccount>(u => u.Id == person.UserId, s => s.SetProperty(u => u.IsService, true)));

        var operations = new JsonArray(new JsonObject { ["ref"] = "mint", ["operationId"] = await CreateUserApiKeyOperationIdAsync(), ["routeValues"] = new JsonObject { ["userId"] = person.UserId }, ["body"] = new JsonObject { ["purpose"] = purpose } });
        var plan = await SendAsAgentAsync(agentKey, "/api/v2/plans", new JsonObject { ["operations"] = operations });

        plan["data"]!["operations"]![0]!["blockers"]!.AsArray().Select(b => b!["code"]!.GetValue<string>()).ShouldContain("RevealNeedsAPerson", plan.ToJsonString());
        plan["data"]!["token"].ShouldBeNull();
        (await ScalarAsync($"SELECT count(*)::text FROM user_account_api_key WHERE description = '{purpose}'")).ShouldBe("0");
    }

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

        (await _fixture.Run<IVariableEncryptionService, string>(e => e.DecryptVariableValueAsync(stored, setId))).ShouldBe(secret, "the mask an agent sent back keeps the stored value");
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

    [Fact]
    public async Task AnAgentsReplayedApply_CarriesTheSameLink_NeverTheKey()
    {
        var person = await CreateAdministratorAsync();
        var agentKey = await RawKeyAsync(person, ApiKeyKind.AiAgent);

        var (first, again) = await MintAndReplayAsync(agentKey, person.UserId);

        again["data"]!["operations"]![0]!["data"]!["revealUrl"]!.GetValue<string>().ShouldBe(first["data"]!["operations"]![0]!["data"]!["revealUrl"]!.GetValue<string>(), again.ToJsonString());
        (again["data"]!["operations"]![0]!["data"]!["apiKey"]?.GetValue<string>()).ShouldBeNull("the stored answer never held the key");
        (await ScalarAsync("SELECT count(*)::text FROM secret_slot WHERE kind = 2 AND user_id = " + person.UserId)).ShouldBe("1", "a replay keeps nothing new");
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private sealed record Person(int UserId, string Jwt);

    private sealed record Sent(HttpStatusCode Status, JsonNode Body, string Raw);

    private async Task<JsonNode> MintThroughAConfirmedPlanAsync(string agentKey, int userId) => (await MintAndReplayAsync(agentKey, userId, replay: false)).First;

    // Plans the mint (POST api/v2/users/{userId}/api-keys) with the agent key, applies it unconfirmed (409), then confirmed; and, when asked, sends the confirmed apply again.
    private async Task<(JsonNode First, JsonNode Again)> MintAndReplayAsync(string agentKey, int userId, bool replay = true)
    {
        var operations = new JsonArray(new JsonObject { ["ref"] = "mint", ["operationId"] = await CreateUserApiKeyOperationIdAsync(), ["routeValues"] = new JsonObject { ["userId"] = userId }, ["body"] = new JsonObject { ["purpose"] = $"minted by an agent {Guid.NewGuid():N}" } });
        var plan = await SendAsAgentAsync(agentKey, "/api/v2/plans", new JsonObject { ["operations"] = operations.DeepClone() });
        var token = plan["data"]!["token"]!.GetValue<string>();
        var unconfirmed = await SendAsAgentAsync(agentKey, "/api/v2/plans/apply", new JsonObject { ["operations"] = operations.DeepClone(), ["token"] = token });

        token.ShouldNotBe(EndpointSecretFields.MaskedValue, "a plan token is delivered to the agent: it applies the plan with it");
        unconfirmed["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired", unconfirmed.ToJsonString());

        var confirmed = new JsonObject { ["operations"] = operations.DeepClone(), ["token"] = token, ["confirmedPlanId"] = unconfirmed["data"]!["planId"]!.GetValue<string>(), ["confirmationMethod"] = "harness-prompt" };
        var applied = await SendAsAgentAsync(agentKey, "/api/v2/plans/apply", (JsonObject)confirmed.DeepClone());

        applied["data"]!["operations"]![0]!["status"]!.GetValue<int>().ShouldBe(1, applied.ToJsonString());

        return (applied, replay ? await SendAsAgentAsync(agentKey, "/api/v2/plans/apply", confirmed) : null);
    }

    private async Task<string> CreateUserApiKeyOperationIdAsync()
    {
        var document = Squid.E2ETests.OpenApi.OpenApiHttp.Parse(await Squid.E2ETests.OpenApi.OpenApiHttp.ReadDocumentJsonAsync(_fixture, Squid.Api.OpenApi.OpenApiDocuments.Canonical)).Document;

        return document.Paths["/api/v2/users/{userId}/api-keys"].Operations[Microsoft.OpenApi.Models.OperationType.Post].OperationId;
    }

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
        var created = await SendAsync(HttpMethod.Post, "/api/v2/users/me/api-keys", jwt: person.Jwt, body: new JsonObject { ["purpose"] = $"masking e2e {Guid.NewGuid():N}", ["kind"] = (int)kind });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Body["data"]!["apiKey"]!.GetValue<string>();
    }

    /// <summary>A fresh user in the seeded administrators team (Space Owner of the default space), with a JWT.</summary>
    private async Task<Person> CreateAdministratorAsync()
    {
        var userName = $"masking-{Guid.NewGuid():N}";
        var user = await _fixture.CreateUserAsync(userName, Password);

        await _fixture.Run<ITeamDataProvider>(teams => JoinAdministratorsAsync(teams, user.UserAccount.Id));

        return new Person(user.UserAccount.Id, (await _fixture.LoginAsync(userName, Password)).AccessToken);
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
