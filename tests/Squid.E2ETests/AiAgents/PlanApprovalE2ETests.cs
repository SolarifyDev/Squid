using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: a person's approval of a High plan over HTTP through the production API host (JWT and API-key authentication, canonical routes, the
/// real operation binder, the whole Mediator pipe, the exception filter) on a TestServer over a real, isolated Postgres database. An AI agent previews
/// a plan that deletes an environment and is refused with 409 ConfirmationRequired; it cannot approve or list approvals itself; the person signed in
/// approves the plan through the endpoint; the agent applies again without any <c>confirmedPlanId</c> and the deletion runs exactly once.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class PlanApprovalE2ETests : IClassFixture<ApiHostE2EFixture<PlanApprovalE2ETests>>, IAsyncLifetime
{
    private const string ApplyPath = "/api/v2/plans/apply";

    private readonly ApiHostE2EFixture<PlanApprovalE2ETests> _fixture;

    private RoutingCaller _person;
    private RoutingCaller _agent;

    public PlanApprovalE2ETests(ApiHostE2EFixture<PlanApprovalE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _agent = _person with { ApiKey = await CreateAgentKeyAsync() };
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task APersonsApproval_LetsTheAgentApplyAHighPlanWithoutConfirmingItself_AndTheDeletionRunsOnce()
    {
        var doomed = await InsertEnvironmentAsync();
        var operations = new object[] { new { @ref = "drop", operationId = "Environment_DeleteEnvironments", routeValues = new { id = doomed } } };
        var token = await PlanAsync(operations);

        var refused = await ApplyAsync(operations, token);

        refused.Status.ShouldBe(HttpStatusCode.Conflict, refused.Raw);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        var planId = refused.Data!["planId"]!.GetValue<string>();

        var byAgent = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"/api/v2/plans/{planId}/approve", new { });
        var listedByAgent = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, "/api/v2/plans/approvals/pending?spaceId=1");
        var listed = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/v2/plans/approvals/pending?spaceId=1");

        byAgent.Status.ShouldBe(HttpStatusCode.Forbidden, byAgent.Raw);
        byAgent.Body!["errorKind"]!.GetValue<string>().ShouldBe("HumanOnlyOperation");
        listedByAgent.Status.ShouldBe(HttpStatusCode.Forbidden, listedByAgent.Raw);
        listed.Status.ShouldBe(HttpStatusCode.OK, listed.Raw);
        listed.Data!["items"]!.AsArray().Select(a => a!["planId"]!.GetValue<string>()).ShouldContain(planId);
        listed.Data!["totalCount"]!.GetValue<int>().ShouldBeGreaterThanOrEqualTo(1);
        (await ApplyAsync(operations, token)).Status.ShouldBe(HttpStatusCode.Conflict, "still unconfirmed");

        var approved = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/plans/{planId}/approve", new { });

        approved.Status.ShouldBe(HttpStatusCode.OK, approved.Raw);
        approved.Data!["status"]!.GetValue<int>().ShouldBe(2);
        (await ApplyAsync(operations, token, confirmedPlanId: null)).Status.ShouldBe(HttpStatusCode.OK, "the approval, not the agent's own fields, confirmed it");
        (await ScalarAsync($"SELECT count(*)::text FROM environment WHERE id = {doomed}")).ShouldBe("0");
        (await ScalarAsync($"SELECT status::text FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe("4");
        (await ScalarAsync($"SELECT references_json->>'ConfirmationMethod' || ':' || (references_json->>'Origin') FROM event WHERE category = 25 AND references_json->>'PlanId' = '{planId}'")).ShouldBe("approval:AiAgentKey");

        var again = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/plans/{planId}/approve", new { });

        again.Status.ShouldBe(HttpStatusCode.Conflict, again.Raw);
        again.Body!["errorKind"]!.GetValue<string>().ShouldBe("PlanApprovalAlreadyDecided");
        (await ScalarAsync($"SELECT count(*)::text FROM event WHERE category = 25 AND references_json->>'PlanId' = '{planId}'")).ShouldBe("1", "the plan ran once");
    }

    [Fact]
    public async Task ARejectedPlan_StaysRefused()
    {
        var doomed = await InsertEnvironmentAsync();
        var operations = new object[] { new { @ref = "drop", operationId = "Environment_DeleteEnvironments", routeValues = new { id = doomed } } };
        var token = await PlanAsync(operations);
        var planId = (await ApplyAsync(operations, token)).Data!["planId"]!.GetValue<string>();

        var rejected = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/plans/{planId}/reject", new { });

        rejected.Status.ShouldBe(HttpStatusCode.OK, rejected.Raw);
        rejected.Data!["status"]!.GetValue<int>().ShouldBe(3);
        (await ApplyAsync(operations, token)).Status.ShouldBe(HttpStatusCode.Conflict);

        var selfConfirmed = await ApplyAsync(operations, token, confirmedPlanId: planId, confirmationMethod: "harness-prompt");

        selfConfirmed.Status.ShouldBe(HttpStatusCode.Conflict, selfConfirmed.Raw);
        selfConfirmed.Body!["errorKind"]!.GetValue<string>().ShouldBe("PlanRejected");
        (await ScalarAsync($"SELECT count(*)::text FROM environment WHERE id = {doomed}")).ShouldBe("1");
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private async Task<string> PlanAsync(object[] operations)
    {
        var plan = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, "/api/v2/plans", new { operations });

        plan.Status.ShouldBe(HttpStatusCode.OK, plan.Raw);

        return plan.Data!["token"]?.GetValue<string>() ?? throw new InvalidOperationException($"The preview issued no token: {plan.Raw}");
    }

    private async Task<RoutingAnswer> ApplyAsync(object[] operations, string token, string confirmedPlanId = null, string confirmationMethod = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ApplyPath) { Content = new StringContent(JsonSerializer.Serialize(new { operations, token, confirmedPlanId, confirmationMethod }), Encoding.UTF8, "application/json") };

        request.Headers.Add("X-API-KEY", _agent.ApiKey);
        request.Headers.Add("X-Space-Id", "1");

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    private async Task<string> CreateAgentKeyAsync()
    {
        var created = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"plan approval e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    // ── Database ────────────────────────────────────────────────────────────

    private async Task<int> InsertEnvironmentAsync()
    {
        var environment = new Squid.Core.Persistence.Entities.Deployments.Environment { Name = $"doomed-{Guid.NewGuid():N}", Slug = $"doomed-{Guid.NewGuid():N}", SpaceId = 1 };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(environment);
            await unitOfWork.SaveChangesAsync();
        });

        return environment.Id;
    }

    private Task<string> ScalarAsync(string sql) => _fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });
}
