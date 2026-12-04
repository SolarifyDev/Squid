using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Api.OpenApi;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Plans;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.OpenApi;
using Squid.E2ETests.Routing;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: an AI agent connecting a target through the canonical registration operations, over HTTP through the production API host
/// (API-key authentication, the real operation binder over the hosted route table, the whole Mediator pipe with the AI-agent gate, idempotency
/// and dry run, the exception filter) on a TestServer over a real, isolated Postgres database, by a Space Owner's AiAgent key. A direct call is
/// 428 PlanRequired; a plan is High and answers 409 ConfirmationRequired until a person confirms it; a registration's secret inputs are marked in
/// the canonical document and never stored by the plan, its idempotency records or events; and the install scripts, which hand out the shared
/// bootstrap key, can be neither called nor planned by an agent.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class ConnectTargetPlanE2ETests : IClassFixture<ApiHostE2EFixture<ConnectTargetPlanE2ETests>>, IAsyncLifetime
{
    private const string Plans = "/api/v2/plans";
    private const string ApplyPath = "/api/v2/plans/apply";
    private const int High = 3;
    private const int Blocked = 2;

    private readonly ApiHostE2EFixture<ConnectTargetPlanE2ETests> _fixture;

    private RoutingCaller _agent;

    public ConnectTargetPlanE2ETests(ApiHostE2EFixture<ConnectTargetPlanE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

        _agent = owner with { ApiKey = await CreateAgentKeyAsync(owner) };
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // The install scripts hand out the shared bootstrap key (an internal user's, valid in every space and never gated as an AI agent), so they
    // have no canonical operation: an agent can neither call one nor name one in a plan.
    [Theory]
    [InlineData("/api/machines/generate-tentacle-install-script", "Machine_GenerateTentacleInstallScript")]
    [InlineData("/api/machines/generate-kubernetes-agent-install-script", "Machine_GenerateKubernetesAgentInstallScript")]
    public async Task AnInstallScript_CanNeitherBeCalledNorPlannedByAnAgent(string legacyPath, string operationId)
    {
        var body = new { machineName = $"m-{Guid.NewGuid():N}", agentName = $"a-{Guid.NewGuid():N}", serverUrl = "https://squid.example", spaceId = 1 };

        var direct = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, legacyPath, body);
        var plan = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, Plans, new { operations = new object[] { new { @ref = "script", operationId, body } } });

        direct.Code.ShouldBe(403, direct.Raw);
        direct.Body!["errorKind"]!.GetValue<string>().ShouldBe("NotAvailableToAiAgents");
        direct.Data.ShouldBeNull(direct.Raw);
        plan.Status.ShouldBe(HttpStatusCode.OK, plan.Raw);
        plan.Data!["token"].ShouldBeNull("a plan naming an install script is blocked, so no token is issued");
        plan.Data["operations"]![0]!["outcome"]!.GetValue<int>().ShouldBe(Blocked, plan.Raw);

        using var scope = _fixture.Services.CreateScope();
        var plannable = scope.ServiceProvider.GetRequiredService<IPlannableOperations>();

        plannable.WhyNotPlannable(typeof(GenerateTentacleInstallScriptCommand)).ShouldNotBeNull();
        plannable.WhyNotPlannable(typeof(GenerateKubernetesAgentInstallScriptCommand)).ShouldNotBeNull();
    }

    [Fact]
    public async Task ATarget_IsRegisteredByAnAgent_OnlyThroughAConfirmedPlan()
    {
        var name = $"agent-ssh-{Guid.NewGuid():N}";
        var body = new { machineName = name, host = "10.0.0.9", spaceId = 1 };
        var operations = new object[] { new { @ref = "target", operationId = "Machine_CreateSshRegistration", body } };

        var direct = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, "/api/v2/machines/registrations/ssh", body);
        var plan = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, Plans, new { operations });
        var token = plan.Data!["token"]!.GetValue<string>();
        var unconfirmed = await ApplyAsync(operations, token);
        var notYet = await ScalarAsync($"SELECT count(*)::text FROM machine WHERE name = '{name}'");
        var confirmed = await ApplyAsync(operations, token, unconfirmed.Data!["planId"]!.GetValue<string>(), "harness-prompt");

        direct.Status.ShouldBe((HttpStatusCode)428, direct.Raw);
        plan.Data["risk"]!.GetValue<int>().ShouldBe(High);
        unconfirmed.Body!["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        notYet.ShouldBe("0");
        confirmed.Status.ShouldBe(HttpStatusCode.OK, confirmed.Raw);
        var machineId = confirmed.Data!["operations"]![0]!["data"]!["machineId"]!.GetValue<int>();
        (await ScalarAsync($"SELECT name FROM machine WHERE id = {machineId}")).ShouldBe(name);
    }

    // What a registration's secret inputs are kept as once applied through a plan: the target's endpoint holds them (as the legacy route
    // stores them); no idempotency record (the operation's or the apply call's) and no event does.
    [Fact]
    public async Task ARegistrationsSecretInputs_AreNeverStoredByThePlanOrItsIdempotencyRecordsOrEvents()
    {
        var (proxyPassword, gatewayToken, hooksToken) = ($"proxy-{Guid.NewGuid():N}", $"gateway-{Guid.NewGuid():N}", $"hooks-{Guid.NewGuid():N}");
        var operations = new object[]
        {
            new { @ref = "ssh", operationId = "Machine_CreateSshRegistration", body = new { machineName = $"agent-ssh-{Guid.NewGuid():N}", host = "10.0.0.10", proxyType = 1, proxyHost = "proxy.example", proxyPort = 3128, proxyUsername = "squid", proxyPassword, spaceId = 1 } },
            new { @ref = "claw", operationId = "Machine_CreateOpenClawRegistration", body = new { machineName = $"agent-claw-{Guid.NewGuid():N}", baseUrl = "https://claw.example", inlineGatewayToken = gatewayToken, inlineHooksToken = hooksToken, spaceId = 1 } }
        };
        var plan = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, Plans, new { operations });
        var token = plan.Data!["token"]!.GetValue<string>();
        var unconfirmed = await ApplyAsync(operations, token);
        var applyKey = $"apply-{Guid.NewGuid():N}";

        var applied = await ApplyAsync(operations, token, unconfirmed.Data!["planId"]!.GetValue<string>(), "harness-prompt", applyKey);

        applied.Status.ShouldBe(HttpStatusCode.OK, applied.Raw);
        applied.Data!["status"]!.GetValue<int>().ShouldBe(1, applied.Raw);

        foreach (var secret in new[] { proxyPassword, gatewayToken, hooksToken })
        {
            plan.Raw.ShouldNotContain(secret, Case.Sensitive);
            applied.Raw.ShouldNotContain(secret, Case.Sensitive);
            (await ScalarAsync($"SELECT count(*)::text FROM idempotency_record r WHERE position('{secret}' in r::text) > 0")).ShouldBe("0", "an idempotency record keeps a keyed hash of the request, never its secrets");
            (await ScalarAsync($"SELECT count(*)::text FROM event e WHERE position('{secret}' in e::text) > 0")).ShouldBe("0");
        }
    }

    [Theory]
    [InlineData("RegisterSshCommand", "proxyPassword")]
    [InlineData("RegisterOpenClawCommand", "inlineGatewayToken")]
    [InlineData("RegisterOpenClawCommand", "inlineHooksToken")]
    [InlineData("KubernetesApiEndpointProxyConfig", "password")]
    public async Task TheCanonicalDocument_MarksARegistrationsSecretInputs(string schema, string property)
    {
        var document = OpenApiHttp.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Canonical)).Document;

        document.Components.Schemas[schema].Properties[property].Extensions.ShouldContainKey(SecretFieldSchemaFilter.Extension);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private async Task<RoutingAnswer> ApplyAsync(object[] operations, string token, string confirmedPlanId = null, string confirmationMethod = null, string key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ApplyPath) { Content = new StringContent(JsonSerializer.Serialize(new { operations, token, confirmedPlanId, confirmationMethod }), Encoding.UTF8, "application/json") };

        request.Headers.Add("X-API-KEY", _agent.ApiKey);
        request.Headers.Add("X-Space-Id", "1");

        if (key != null) request.Headers.TryAddWithoutValidation("Idempotency-Key", key);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    private async Task<string> CreateAgentKeyAsync(RoutingCaller owner)
    {
        var created = await owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"connect target e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    private Task<string> ScalarAsync(string sql) => _fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });
}
