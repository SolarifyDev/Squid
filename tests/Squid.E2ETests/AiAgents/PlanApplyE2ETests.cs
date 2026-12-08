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
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: <c>POST api/v2/plans</c> then <c>POST api/v2/plans/apply</c> over HTTP through the production API host (JWT and API-key
/// authentication, canonical routes, the real operation binder over the hosted route table, the whole Mediator pipe, the exception filter) on a
/// TestServer over a real, isolated Postgres database, by a Space Owner. A batch (create a project group, create a project in it through a
/// reference, rename that project) applies in order; a changed resource is a 409 drift; applying a token again never runs an operation twice; a High plan answers 409
/// ConfirmationRequired with its summary until it is confirmed; a failure stops the plan and is reported with what was applied.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class PlanApplyE2ETests : IClassFixture<ApiHostE2EFixture<PlanApplyE2ETests>>, IAsyncLifetime
{
    private const string Plans = "/api/v2/plans";
    private const string ApplyPath = "/api/v2/plans/apply";

    private readonly ApiHostE2EFixture<PlanApplyE2ETests> _fixture;

    private RoutingCaller _owner;
    private int _lifecycleId;

    public PlanApplyE2ETests(ApiHostE2EFixture<PlanApplyE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _lifecycleId = await InsertAsync(new Lifecycle { Name = $"plan-apply-{Guid.NewGuid():N}", Slug = $"plan-apply-{Guid.NewGuid():N}", SpaceId = 1 }, l => l.Id);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("Jwt", 0)]
    [InlineData("UserKey", 0)]
    [InlineData("AiAgentKey", 1)]
    public async Task ABatch_AppliesInOrder_ThroughItsReferences_AndRecordsTheEventWithTheCallersOrigin(string caller, int origin)
    {
        var (agent, credential) = await CallerAsync(caller);
        var group = $"group-{Guid.NewGuid():N}";
        var operations = new object[] { CreateGroup("grp", group), CreateProject("proj", $"proj-{Guid.NewGuid():N}"), RenameProject("rename", "renamed") };

        var token = await PlanAsync(agent, credential, operations);
        var applied = await ApplyAsync(agent, credential, operations, token);

        applied.Status.ShouldBe(HttpStatusCode.OK, applied.Raw);
        applied.Data!["status"]!.GetValue<int>().ShouldBe(1, applied.Raw);
        Statuses(applied).ShouldBe(["grp:1", "proj:1", "rename:1"]);
        var groupId = applied.Data["operations"]![0]!["data"]!["id"]!.GetValue<int>();
        applied.Data["operations"]![1]!["data"]!["projectGroupId"]!.GetValue<int>().ShouldBe(groupId);
        (await ScalarAsync($"SELECT name FROM project WHERE project_group_id = {groupId}")).ShouldBe("renamed");
        (await ScalarAsync($"SELECT origin::text FROM event WHERE category = 25 AND references_json->>'PlanId' = '{applied.Data["planId"]!.GetValue<string>()}'")).ShouldBe(origin.ToString());
    }

    [Fact]
    public async Task AResourceChangedSincePreview_Is409PlanDrifted_AndNothingRuns()
    {
        var environment = await InsertAsync(new Squid.Core.Persistence.Entities.Deployments.Environment { Name = $"drift-{Guid.NewGuid():N}", Slug = $"drift-{Guid.NewGuid():N}", SpaceId = 1 }, e => e.Id);
        var renamed = $"renamed-{Guid.NewGuid():N}";
        var operations = new object[] { new { @ref = "upd", operationId = "Environment_UpdateEnvironment", routeValues = new { id = environment }, body = new { name = renamed, slug = renamed } } };
        var token = await PlanAsync(_owner, Credential.Jwt, operations);
        await ExecuteAsync($"UPDATE environment SET last_modified_date = last_modified_date + interval '1 second' WHERE id = {environment}");

        var drifted = await ApplyAsync(_owner, Credential.Jwt, operations, token);

        drifted.Status.ShouldBe(HttpStatusCode.Conflict, drifted.Raw);
        drifted.Body!["errorKind"]!.GetValue<string>().ShouldBe("PlanDrifted");
        (await ScalarAsync($"SELECT count(*)::text FROM environment WHERE name = '{renamed}'")).ShouldBe("0");
    }

    [Fact]
    public async Task ARetryWithTheSameKeyReplaysTheCall_AnotherKeyResumesThePlan_AndNothingRunsTwice()
    {
        var name = $"once-{Guid.NewGuid():N}";
        var operations = new object[] { CreateEnvironment("env", name) };
        var token = await PlanAsync(_owner, Credential.ApiKey, operations);
        var key = $"apply-{Guid.NewGuid():N}";

        var first = await ApplyAsync(_owner, Credential.ApiKey, operations, token, key: key);
        var replayed = await ApplyAsync(_owner, Credential.ApiKey, operations, token, key: key);
        var resumed = await ApplyAsync(_owner, Credential.ApiKey, operations, token, key: $"other-{Guid.NewGuid():N}");

        first.Status.ShouldBe(HttpStatusCode.OK, first.Raw);
        replayed.Status.ShouldBe(HttpStatusCode.OK, replayed.Raw);
        replayed.Header("Idempotent-Replayed").ShouldBe("true");
        Statuses(replayed).ShouldBe(Statuses(first));
        resumed.Status.ShouldBe(HttpStatusCode.OK, resumed.Raw);
        Statuses(resumed).ShouldBe(Statuses(first));
        resumed.Header("Idempotent-Replayed").ShouldBeNull("the call itself is new; only its operations answered their first results");
        (await ScalarAsync($"SELECT count(*)::text FROM environment WHERE name = '{name}'")).ShouldBe("1");
    }

    [Fact]
    public async Task AHighPlan_Is409ConfirmationRequiredWithItsSummary_UntilItIsConfirmed_ThenApplies()
    {
        var agent = _owner with { ApiKey = await CreateKeyAsync(ApiKeyKind.AiAgent) };
        var doomed = await InsertAsync(new Squid.Core.Persistence.Entities.Deployments.Environment { Name = $"doomed-{Guid.NewGuid():N}", Slug = $"doomed-{Guid.NewGuid():N}", SpaceId = 1 }, e => e.Id);
        var operations = new object[] { new { @ref = "drop", operationId = "Environment_DeleteEnvironments", routeValues = new { id = doomed } } };
        var token = await PlanAsync(agent, Credential.ApiKey, operations);

        var unconfirmed = await ApplyAsync(agent, Credential.ApiKey, operations, token);

        unconfirmed.Status.ShouldBe(HttpStatusCode.Conflict, unconfirmed.Raw);
        unconfirmed.Body!["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        var planId = unconfirmed.Data!["planId"]!.GetValue<string>();
        unconfirmed.Data["risk"]!.GetValue<int>().ShouldBe(3);
        unconfirmed.Data["operations"]![0]!["summary"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        unconfirmed.Data["operations"]![0]!["targets"]!.AsArray().Select(t => t!["id"]!.GetValue<int>()).ShouldBe([doomed], "the server names what the person confirms");
        unconfirmed.Data["operations"]![0]!["diff"]!["changes"]!.AsArray().Select(c => c!["path"]!.GetValue<string>()).ShouldContain("/name", "a delete shows what it deletes");
        (await ScalarAsync($"SELECT count(*)::text FROM environment WHERE id = {doomed}")).ShouldBe("1");

        var confirmed = await ApplyAsync(agent, Credential.ApiKey, operations, token, planId, "harness-prompt");

        confirmed.Status.ShouldBe(HttpStatusCode.OK, confirmed.Raw);
        Statuses(confirmed).ShouldBe(["drop:1"]);
        (await ScalarAsync($"SELECT count(*)::text FROM environment WHERE id = {doomed}")).ShouldBe("0");
        (await ScalarAsync($"SELECT references_json->>'ConfirmationMethod' || ':' || (references_json->>'Origin') FROM event WHERE category = 25 AND references_json->>'PlanId' = '{planId}'")).ShouldBe("harness-prompt:AiAgentKey");
    }

    [Fact]
    public async Task AFailure_StopsThePlan_AndIsReportedWithWhatWasApplied()
    {
        var kept = $"kept-{Guid.NewGuid():N}";
        var never = $"never-{Guid.NewGuid():N}";
        var operations = new object[] { CreateEnvironment("env", kept), new { @ref = "bad", operationId = "Environment_UpdateEnvironment", routeValues = new { id = new JsonObject { ["$ref"] = "env", ["path"] = "/environment/nope" } }, body = new { name = "x", slug = "x" } }, CreateEnvironment("after", never) };
        var token = await PlanAsync(_owner, Credential.Jwt, operations);

        var applied = await ApplyAsync(_owner, Credential.Jwt, operations, token);

        applied.Status.ShouldBe(HttpStatusCode.OK, applied.Raw);
        applied.Data!["status"]!.GetValue<int>().ShouldBe(2);
        Statuses(applied).ShouldBe(["env:1", "bad:2", "after:3"]);
        applied.Data["operations"]![1]!["errors"]![0]!["code"]!.GetValue<string>().ShouldBe("InvalidReference");
        (await ScalarAsync($"SELECT count(*)::text FROM environment WHERE name IN ('{kept}', '{never}')")).ShouldBe("1");
    }

    [Fact]
    public async Task ARequestOtherThanThePreviewed_Is422PlanRequestMismatch()
    {
        var operations = new object[] { CreateEnvironment("env", $"a-{Guid.NewGuid():N}") };
        var token = await PlanAsync(_owner, Credential.Jwt, operations);

        var mismatch = await ApplyAsync(_owner, Credential.Jwt, [CreateEnvironment("env", $"b-{Guid.NewGuid():N}")], token);

        mismatch.Status.ShouldBe(HttpStatusCode.UnprocessableEntity, mismatch.Raw);
        mismatch.Body!["errorKind"]!.GetValue<string>().ShouldBe("PlanRequestMismatch");
    }

    // ── Operations ──────────────────────────────────────────────────────────

    private static object CreateGroup(string reference, string name) => new { @ref = reference, operationId = "ProjectGroup_CreateProjectGroup", body = new { projectGroup = new { name, slug = name, description = "", spaceId = 1 } } };

    private object CreateProject(string reference, string name) => new { @ref = reference, operationId = "Project_CreateProject", body = new { project = new { name, slug = name, lifecycleId = _lifecycleId, json = "{}", spaceId = 1, projectGroupId = Ref("grp", "/id") } } };

    private object RenameProject(string reference, string name) => new { @ref = reference, operationId = "Project_UpdateProject", routeValues = new { id = Ref("proj", "/id") }, body = new { project = new { name, slug = $"{name}-{Guid.NewGuid():N}", lifecycleId = _lifecycleId, json = "{}", spaceId = 1, projectGroupId = Ref("grp", "/id") } } };

    private static object CreateEnvironment(string reference, string name) => new { @ref = reference, operationId = "Environment_CreateEnvironment", body = new { name, slug = name } };

    private static JsonObject Ref(string reference, string path) => new() { ["$ref"] = reference, ["path"] = path };

    private static List<string> Statuses(RoutingAnswer answer) => answer.Data!["operations"]!.AsArray().Select(o => $"{o!["ref"]!.GetValue<string>()}:{o["status"]!.GetValue<int>()}").ToList();

    // ── Calls ───────────────────────────────────────────────────────────────

    private async Task<(RoutingCaller Caller, Credential Credential)> CallerAsync(string caller) => caller switch
    {
        "AiAgentKey" => (_owner with { ApiKey = await CreateKeyAsync(ApiKeyKind.AiAgent) }, Credential.ApiKey),
        "UserKey" => (_owner, Credential.ApiKey),
        _ => (_owner, Credential.Jwt)
    };

    private async Task<string> PlanAsync(RoutingCaller caller, Credential credential, object[] operations)
    {
        var plan = await caller.SendAsync(_fixture.Client, credential, HttpMethod.Post, Plans, new { operations });

        plan.Status.ShouldBe(HttpStatusCode.OK, plan.Raw);

        return plan.Data!["token"]?.GetValue<string>() ?? throw new InvalidOperationException($"The preview issued no token: {plan.Raw}");
    }

    private async Task<RoutingAnswer> ApplyAsync(RoutingCaller caller, Credential credential, object[] operations, string token, string confirmedPlanId = null, string confirmationMethod = null, string key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ApplyPath) { Content = new StringContent(JsonSerializer.Serialize(new { operations, token, confirmedPlanId, confirmationMethod }), Encoding.UTF8, "application/json") };

        if (credential == Credential.Jwt) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", caller.Jwt);
        else request.Headers.Add("X-API-KEY", caller.ApiKey);

        request.Headers.Add("X-Space-Id", "1");

        if (key != null) request.Headers.TryAddWithoutValidation("Idempotency-Key", key);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    private async Task<string> CreateKeyAsync(ApiKeyKind kind)
    {
        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"plan apply e2e {Guid.NewGuid():N}", kind = (int)kind });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    // ── Database ────────────────────────────────────────────────────────────

    private async Task<int> InsertAsync<T>(T entity, Func<T, int> id) where T : class, Squid.Core.Persistence.Entities.IEntity
    {
        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(entity);
            await unitOfWork.SaveChangesAsync();
        });

        return id(entity);
    }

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
