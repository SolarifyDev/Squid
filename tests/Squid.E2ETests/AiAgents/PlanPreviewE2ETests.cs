using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: <c>POST api/v2/plans</c> over HTTP through the production API host (JWT and API-key authentication, canonical routes, the real
/// operation binder over the hosted route table, the Mediator pipe ending in the dry-run step) on a TestServer over a real, isolated Postgres
/// database, by a caller holding a real built-in role (JWT, User key, AiAgent key). Operation ids are the ones the canonical OpenAPI document publishes. Previews of a create,
/// an update, a delete and a deployment answer what each would do, write no row of any table, and issue a token; what cannot be planned is a
/// blocker with a stable code, a malformed plan is a 400, references to an earlier result are deferred, and an AI agent previewing a human-only command is told so before it tries.
/// A deployment and a variable-set save get rich previews from their real services: a missing release, an environment the lifecycle refuses
/// and a variable scoped to another space's environment are blockers, a sensitive value never comes back, and a protected environment is a risk reason.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class PlanPreviewE2ETests : IClassFixture<ApiHostE2EFixture<PlanPreviewE2ETests>>, IAsyncLifetime
{
    private const string Plans = "/api/v2/plans";

    private readonly ApiHostE2EFixture<PlanPreviewE2ETests> _fixture;

    private RoutingCaller _owner;
    private DeliveryWorld _world;
    private int _releaseId;
    private int _doomedId;

    public PlanPreviewE2ETests(ApiHostE2EFixture<PlanPreviewE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _world = await DeliverySeed.CreateAsync(_fixture, $"plan-{Guid.NewGuid():N}"[..20]);
        _releaseId = await DeployableReleaseAsync(_world);
        _doomedId = await InsertAsync(new Squid.Core.Persistence.Entities.Deployments.Environment { Name = $"doomed-{Guid.NewGuid():N}", Slug = $"doomed-{Guid.NewGuid():N}", SpaceId = 1 }, e => e.Id);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task PreviewOfACreateUpdateDeleteAndDeployment_AnswersEachOne_WritesNothing_AndIssuesAToken(Credential credential)
    {
        // The first call with an API key stamps its last_used_at (authentication bookkeeping, at most hourly): make it before the snapshot.
        await PlanAsync(credential, Create("warm-up"));

        var before = await SnapshotAsync();

        var answer = await PlanAsync(credential, Create("create"), Update("update", _world.EnvironmentId), Delete("delete", _doomedId), Deploy("deploy"));

        (await SnapshotAsync()).ShouldBe(before, "a preview writes no row of any table: no resource, no event, no idempotency key");
        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        Outcomes(answer).ShouldBe(["create:Ready", "update:Ready", "delete:Ready", "deploy:Ready"], answer.Raw);
        answer.Data!["token"]!.GetValue<string>().ShouldStartWith("sqp1.");
        answer.Data["risk"]!.GetValue<int>().ShouldBe(3);
        answer.Data["requiresConfirmation"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task Preview_DescribesSummaryRiskTargetsPermissionsAndTheDiff()
    {
        var answer = await PlanAsync(Credential.ApiKey, Update("update", _world.EnvironmentId), Delete("delete", _doomedId), Deploy("deploy"));
        var operations = answer.Data!["operations"]!.AsArray();
        var (update, delete, deploy) = (operations[0]!, operations[1]!, operations[2]!);

        update["message"]!.GetValue<string>().ShouldBe("UpdateEnvironmentCommand");
        update["summary"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        update["risk"]!.GetValue<int>().ShouldBe(2);
        Paths(update["diff"]!).ShouldContain("/name");
        Paths(update["diff"]!).ShouldNotContain("/id");
        Paths(delete["diff"]!).ShouldContain("/name");
        deploy["targets"]!.AsArray().Select(t => t!["id"]!.GetValue<int>()).ShouldBe([_releaseId, _world.EnvironmentId]);
        deploy["permissions"]!.AsArray().Select(p => $"{p!["permission"]!.GetValue<string>()}:{p["granted"]!.GetValue<bool>()}").ShouldBe(["DeploymentCreate:True"]);
    }

    [Fact]
    public async Task WhatCannotBePlanned_IsABlockerWithAStableCode_AndThePlanGetsNoToken()
    {
        var answer = await PlanAsync(Credential.Jwt, new { @ref = "nope", operationId = "Nope_Missing" }, new { @ref = "read", operationId = "Environment_GetEnvironment", routeValues = new { id = _world.EnvironmentId } }, new { @ref = "noid", operationId = "Environment_UpdateEnvironment", body = new { name = "x" } });

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        Outcomes(answer).ShouldBe(["nope:Blocked", "read:Blocked", "noid:Blocked"]);
        answer.Data!["operations"]!.AsArray().Select(o => o!["blockers"]![0]!["code"]!.GetValue<string>()).ShouldBe(["UnknownOperation", "ReadsAreNotPlanned", "MissingRouteValue"]);
        answer.Data["token"].ShouldBeNull();
    }

    [Fact]
    public async Task AReferenceToAnEarlierResult_IsDeferred_AndThePlanStillGetsAToken()
    {
        var answer = await PlanAsync(Credential.Jwt, Create("dev"), new { @ref = "rename", operationId = "Environment_UpdateEnvironment", routeValues = new { id = new JsonObject { ["$ref"] = "dev", ["path"] = "/environment/id" } }, body = new { name = "Renamed", slug = "renamed" } });

        Outcomes(answer).ShouldBe(["dev:Ready", "rename:Deferred"], answer.Raw);
        answer.Data!["operations"]![1]!["diff"]!["unavailableReason"]!.GetValue<string>().ShouldBe("UnresolvedReference");
        answer.Data["token"]!.GetValue<string>().ShouldStartWith("sqp1.");
    }

    [Fact]
    public async Task AMalformedPlan_IsRefusedWith400()
    {
        var answer = await PlanAsync(Credential.Jwt, Create("same"), Create("same"));

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Raw);
    }

    [Fact]
    public async Task WithoutCredentials_ThePlanEndpointIsUnauthorized()
    {
        using var response = await _fixture.Client.PostAsync(Plans, new StringContent("""{"operations":[]}""", System.Text.Encoding.UTF8, "application/json"));

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("AiAgentKey", true)]
    [InlineData("UserKey", false)]
    [InlineData("Jwt", false)]
    public async Task PreviewOfAHumanOnlyCommand_IsBlockedForAnAiAgentOnly_AndWritesNothing(string caller, bool refused)
    {
        var credential = caller == "Jwt" ? Credential.Jwt : Credential.ApiKey;
        var agent = caller == "AiAgentKey" ? _owner with { ApiKey = await CreateKeyAsync(ApiKeyKind.AiAgent) } : _owner;
        var operations = new object[] { new { @ref = "submit", operationId = "Interruption_SubmitInterruption", routeValues = new { id = 999_999 }, body = new { interruptionId = 999_999, values = new { Result = "Proceed" } } }, new { @ref = "protect", operationId = "Environment_UpdateEnvironmentProtection", routeValues = new { id = _world.EnvironmentId }, body = new { isProtected = true } } };
        await agent.SendAsync(_fixture.Client, credential, HttpMethod.Post, Plans, new { operations });
        var before = await SnapshotAsync();

        var answer = await agent.SendAsync(_fixture.Client, credential, HttpMethod.Post, Plans, new { operations });

        (await SnapshotAsync()).ShouldBe(before);
        Outcomes(answer).ShouldBe(refused ? ["submit:Blocked", "protect:Blocked"] : ["submit:Ready", "protect:Ready"], answer.Raw);
        answer.Data!["operations"]!.AsArray().SelectMany(o => o!["blockers"]!.AsArray()).Select(b => b!["code"]!.GetValue<string>()).ShouldBe(refused ? ["HumanOnlyOperation", "HumanOnlyOperation"] : []);
        (answer.Data["token"] == null).ShouldBe(refused);
    }

    // ── Rich previews ───────────────────────────────────────────────────────

    [Fact]
    public async Task ADeploymentPreview_IsRich_AndAReleaseThatDoesNotExistIsABlockerUnderAStableCode()
    {
        var missing = new { @ref = "missing", operationId = "Deployment_CreateDeployment", body = new { releaseId = 987_654_321, environmentId = _world.EnvironmentId } };
        var outside = new { @ref = "outside", operationId = "Deployment_CreateDeployment", body = new { releaseId = _releaseId, environmentId = _doomedId } };
        var before = await SnapshotAsync();

        var answer = await PlanAsync(Credential.Jwt, Deploy("deploy"), missing, outside);
        var operations = answer.Data!["operations"]!.AsArray();

        (await SnapshotAsync()).ShouldBe(before, "a rich preview reads only");
        Outcomes(answer).ShouldBe(["deploy:Ready", "missing:Blocked", "outside:Blocked"], answer.Raw);
        operations.Select(o => o!["completeness"]!.GetValue<int>()).ShouldBe([2, 2, 2]);
        operations.Select(o => string.Join(",", o!["blockers"]!.AsArray().Select(b => b!["code"]!.GetValue<string>()))).ShouldBe(["", "ReleaseNotFound", "EnvironmentNotAllowedByLifecycle"]);
        operations[0]!["rich"]!["canDeploy"]!.GetValue<bool>().ShouldBeTrue();
        answer.Data["token"].ShouldBeNull();
    }

    [Fact]
    public async Task AVariableSetSave_HidesSensitiveValues_BlocksAScopeOfAnotherSpace_AndReportsAProtectedEnvironment()
    {
        var world = await DeliverySeed.CreateAsync(_fixture, $"plan-vars-{Guid.NewGuid():N}"[..20]);
        var variableSetId = await _fixture.Run<SquidDbContext, int>(db => db.Set<Project>().Where(p => p.Id == world.ProjectId).Select(p => p.VariableSetId).SingleAsync());
        var foreignId = await InsertAsync(new Squid.Core.Persistence.Entities.Deployments.Environment { Name = $"foreign-{Guid.NewGuid():N}", Slug = $"foreign-{Guid.NewGuid():N}", SpaceId = 2 }, e => e.Id);
        var secret = $"e2e-secret-{Guid.NewGuid():N}";

        (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"/api/v2/environments/{world.EnvironmentId}/protection", new { isProtected = true })).Status.ShouldBe(HttpStatusCode.OK);
        var before = await SnapshotAsync();

        var answer = await PlanAsync(Credential.Jwt, SaveVariables("protected", world, variableSetId, secret, world.EnvironmentId), SaveVariables("foreign", world, variableSetId, secret, foreignId));
        var operations = answer.Data!["operations"]!.AsArray();

        (await SnapshotAsync()).ShouldBe(before);
        Outcomes(answer).ShouldBe(["protected:Ready", "foreign:Blocked"], answer.Raw);
        answer.Raw.ShouldNotContain(secret, customMessage: "a sensitive variable's value must never come back in a preview");
        operations.Select(o => o!["completeness"]!.GetValue<int>()).ShouldBe([2, 2]);
        operations[0]!["riskReasons"]!.AsArray().Select(r => $"{r!["code"]!.GetValue<string>()}:{r["environmentId"]!.GetValue<int>()}").ShouldBe([$"ProtectedEnvironment:{world.EnvironmentId}"]);
        operations[0]!["risk"]!.GetValue<int>().ShouldBe(2, "the preview reports the reason; it does not raise the risk");
        operations[1]!["blockers"]!.AsArray().Select(b => b!["code"]!.GetValue<string>()).ShouldBe(["ReferencesOutsideSpace"]);
    }

    private static object SaveVariables(string reference, DeliveryWorld world, int variableSetId, string secret, int environmentId) => new
    {
        @ref = reference,
        operationId = "VariableSet_UpdateVariableSet",
        routeValues = new { id = variableSetId },
        body = new { name = "vars", ownerId = world.ProjectId, ownerType = 1, variables = new object[] { new { name = "Password", value = secret, isSensitive = true }, new { name = "Region", value = "eu", scopes = new[] { new { scopeType = 1, scopeValue = environmentId.ToString() } } } } }
    };

    // ── Operations ──────────────────────────────────────────────────────────

    private static object Create(string reference) => new { @ref = reference, operationId = "Environment_CreateEnvironment", body = new { name = $"{reference}-{Guid.NewGuid():N}", slug = $"{reference}-{Guid.NewGuid():N}" } };

    private static object Update(string reference, int id) => new { @ref = reference, operationId = "Environment_UpdateEnvironment", routeValues = new { id }, body = new { name = $"renamed-{Guid.NewGuid():N}", slug = $"renamed-{Guid.NewGuid():N}" } };

    private static object Delete(string reference, int id) => new { @ref = reference, operationId = "Environment_DeleteEnvironments", routeValues = new { id } };

    private object Deploy(string reference) => new { @ref = reference, operationId = "Deployment_CreateDeployment", body = new { releaseId = _releaseId, environmentId = _world.EnvironmentId } };

    private Task<RoutingAnswer> PlanAsync(Credential credential, params object[] operations) => _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, Plans, new { operations });

    private static List<string> Outcomes(RoutingAnswer answer) => answer.Data!["operations"]!.AsArray().Select(o => $"{o!["ref"]!.GetValue<string>()}:{Outcome(o["outcome"]!.GetValue<int>())}").ToList();

    private static string Outcome(int value) => value switch { 1 => "Ready", 2 => "Blocked", 3 => "Deferred", _ => value.ToString() };

    private static List<string> Paths(JsonNode diff) => diff["changes"]!.AsArray().Select(c => c!["path"]!.GetValue<string>()).ToList();

    private async Task<string> CreateKeyAsync(ApiKeyKind kind)
    {
        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"plan e2e {Guid.NewGuid():N}", kind = (int)kind });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    // ── Database ────────────────────────────────────────────────────────────

    // A release of the project's deployment process as it is now (an empty process deploys anywhere its lifecycle allows).
    private async Task<int> DeployableReleaseAsync(DeliveryWorld world)
    {
        var snapshotId = 0;

        await _fixture.Run<SquidDbContext, IDeploymentSnapshotService>(async (db, snapshots) =>
        {
            var processId = await db.Set<Project>().Where(p => p.Id == world.ProjectId).Select(p => p.DeploymentProcessId).SingleAsync();

            snapshotId = (await snapshots.SnapshotProcessFromIdAsync(processId)).Id;
        });

        return await InsertAsync(new Release { Version = "1.0.0", ProjectId = world.ProjectId, ChannelId = world.ChannelId, ProjectDeploymentProcessSnapshotId = snapshotId, SpaceId = 1, LastModifiedDate = DateTimeOffset.UtcNow }, r => r.Id);
    }

    private async Task<int> InsertAsync<T>(T entity, Func<T, int> id) where T : class, Squid.Core.Persistence.Entities.IEntity
    {
        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(entity);
            await unitOfWork.SaveChangesAsync();
        });

        return id(entity);
    }

    /// <summary>Every row of every table but the replica heartbeat's (a background timer writes it), as text.</summary>
    private Task<SortedDictionary<string, string>> SnapshotAsync() => _fixture.Run<SquidDbContext, SortedDictionary<string, string>>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();

        var tables = new List<string>();

        await using (var list = new NpgsqlCommand("SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' AND table_name <> 'server_replica' ORDER BY table_name", connection))
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));

        var snapshot = new SortedDictionary<string, string>(StringComparer.Ordinal);

        await using (var rows = new NpgsqlCommand(string.Join(" UNION ALL ", tables.Select(t => $"SELECT '{t}', count(*)::text || ':' || md5(coalesce(string_agg(x::text, '|' ORDER BY x::text), '')) FROM \"{t}\" x")), connection))
        await using (var reader = await rows.ExecuteReaderAsync())
            while (await reader.ReadAsync()) snapshot[reader.GetString(0)] = reader.GetString(1);

        return snapshot;
    });
}
