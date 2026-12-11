using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.Core.Services.Deployments.Variables;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Xunit;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;
using VariableEntity = Squid.Core.Persistence.Entities.Deployments.Variable;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the production API host (JWT and API-key authentication, MVC conventions and filters, the Mediator pipeline with space
/// membership, authorization and validation, the global exception filter) on a TestServer over a real, isolated Postgres database. A caller
/// who owns space 1 and a second space saves a space-1 project's variable set (variables scoped to environments) and the steps of its process
/// (actions that run in environments) over the legacy and the canonical routes. Naming an environment of the other space, or one that does
/// not exist, is refused (legacy: HTTP 200 with envelope code 400; canonical: HTTP 400) naming only the kind and the ids, and nothing is
/// written. Environments of space 1 keep being accepted, and a record stored before the rule with an environment of another space keeps
/// saving as long as the write adds no new bad reference. Every id kind a variable scope or a step condition can name is covered by the
/// integration tier; this tier proves the wiring through the hosted pipeline.
/// </summary>
[Trait("Category", "E2E")]
public class SameSpaceVariableAndStepReferencesE2ETests : IClassFixture<ApiHostE2EFixture<SameSpaceVariableAndStepReferencesE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const int Missing = 987654;
    private const string Processes = "/api/v2/deployment-processes";

    public enum Kind { VariableSet, Step }

    public enum Route { Legacy, Canonical }

    private sealed record World(RoutingCaller Caller, PinnedProject Project, int OwnEnvironment, int ForeignEnvironment, int SecondForeignEnvironment);

    private static World _world;

    private readonly ApiHostE2EFixture<SameSpaceVariableAndStepReferencesE2ETests> _fixture;

    public SameSpaceVariableAndStepReferencesE2ETests(ApiHostE2EFixture<SameSpaceVariableAndStepReferencesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync() => _world ??= await SeedWorldAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public static TheoryData<Kind, Route, Credential> Cases()
    {
        var cases = new TheoryData<Kind, Route, Credential>();

        foreach (var kind in Enum.GetValues<Kind>())
        foreach (var route in Enum.GetValues<Route>())
        foreach (var credential in Enum.GetValues<Credential>())
            cases.Add(kind, route, credential);

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Create_NamingAnEnvironmentOfAnotherSpace_IsRefused_AndWritesNothing(Kind kind, Route route, Credential credential)
    {
        var name = UniqueName(kind);

        var answer = await SendCreateAsync(kind, route, credential, name, [_world.OwnEnvironment, _world.ForeignEnvironment]);

        ShouldBeRefused(answer, route, [_world.ForeignEnvironment]);
        (await CountByNameAsync(kind, name)).ShouldBe(0, "a refused create must not leave a record behind");
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Create_NamingAMissingEnvironment_IsRefusedTheSameWay(Kind kind, Route route, Credential credential)
    {
        var answer = await SendCreateAsync(kind, route, credential, UniqueName(kind), [Missing]);

        ShouldBeRefused(answer, route, [Missing]);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Update_AddingAnEnvironmentOfAnotherSpace_IsRefused_AndKeepsTheStoredEnvironments(Kind kind, Route route, Credential credential)
    {
        var id = await SeedAsync(kind, [_world.OwnEnvironment], []);

        var answer = await SendUpdateAsync(kind, route, credential, id, [_world.OwnEnvironment, _world.ForeignEnvironment]);

        ShouldBeRefused(answer, route, [_world.ForeignEnvironment]);
        (await StoredEnvironmentIdsAsync(kind, id)).ShouldBe([_world.OwnEnvironment]);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task CreateAndUpdate_WithEnvironmentsOfTheOwnSpace_StillSucceed(Kind kind, Route route, Credential credential)
    {
        var created = await SendCreateAsync(kind, route, credential, UniqueName(kind), [_world.OwnEnvironment]);
        var id = CreatedId(kind, created);

        var updated = await SendUpdateAsync(kind, route, credential, id, [_world.OwnEnvironment]);

        created.Code.ShouldBe(route == Route.Legacy ? 200 : 201, created.Raw);
        updated.Code.ShouldBe(200, updated.Raw);
        (await StoredEnvironmentIdsAsync(kind, id)).ShouldBe([_world.OwnEnvironment]);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task StoredRecordAlreadyNamingAnotherSpace_KeepsSaving_ButCannotAddAnotherBadReference(Kind kind, Route route, Credential credential)
    {
        var id = await SeedAsync(kind, [_world.OwnEnvironment], [_world.ForeignEnvironment]);

        var kept = await SendUpdateAsync(kind, route, credential, id, [_world.OwnEnvironment, _world.ForeignEnvironment]);
        var added = await SendUpdateAsync(kind, route, credential, id, [_world.OwnEnvironment, _world.ForeignEnvironment, _world.SecondForeignEnvironment]);

        kept.Code.ShouldBe(200, kept.Raw);
        ShouldBeRefused(added, route, [_world.SecondForeignEnvironment]);
        (await StoredEnvironmentIdsAsync(kind, id)).ShouldBe([_world.OwnEnvironment, _world.ForeignEnvironment], ignoreOrder: true);
    }

    // ── Assertions ───────────────────────────────────────────────────────────

    private static void ShouldBeRefused(RoutingAnswer answer, Route route, int[] badIds)
    {
        answer.Status.ShouldBe(route == Route.Legacy ? HttpStatusCode.OK : HttpStatusCode.BadRequest, answer.Raw);
        answer.Code.ShouldBe(400, answer.Raw);
        answer.Body!["msg"]!.GetValue<string>().ShouldBe($"Environment {string.Join(", ", badIds)} not found in space {SpaceId}");
    }

    // ── HTTP ─────────────────────────────────────────────────────────────────

    private Task<RoutingAnswer> SendCreateAsync(Kind kind, Route route, Credential credential, string name, int[] environmentIds)
    {
        var (path, body) = (kind, route) switch
        {
            (Kind.VariableSet, Route.Legacy) => ("/api/variable-sets/create", VariableSetBody(name, environmentIds)),
            (Kind.VariableSet, _) => ("/api/v2/variable-sets", VariableSetBody(name, environmentIds)),
            (_, Route.Legacy) => ("/api/deployment-steps/create", (object)new { processId = _world.Project.ProcessId, step = StepBody(name, environmentIds) }),
            _ => ($"{Processes}/{_world.Project.ProcessId}/steps", new { step = StepBody(name, environmentIds) })
        };

        return _world.Caller.SendAsync(_fixture.Client, credential, HttpMethod.Post, path, body);
    }

    private Task<RoutingAnswer> SendUpdateAsync(Kind kind, Route route, Credential credential, int id, int[] environmentIds)
    {
        var name = UniqueName(kind);

        var (method, path, body) = (kind, route) switch
        {
            (Kind.VariableSet, Route.Legacy) => (HttpMethod.Post, "/api/variable-sets/update", VariableSetBody(name, environmentIds, id)),
            (Kind.VariableSet, _) => (HttpMethod.Put, $"/api/v2/variable-sets/{id}", VariableSetBody(name, environmentIds)),
            (_, Route.Legacy) => (HttpMethod.Post, "/api/deployment-steps/update", (object)new { id, step = StepBody(name, environmentIds) }),
            _ => (HttpMethod.Put, $"{Processes}/{_world.Project.ProcessId}/steps/{id}", new { step = StepBody(name, environmentIds) })
        };

        return _world.Caller.SendAsync(_fixture.Client, credential, method, path, body);
    }

    private static object VariableSetBody(string name, int[] environmentIds, int id) => WithId(VariableSetBody(name, environmentIds), id);

    private static JsonNode WithId(object body, int id)
    {
        var node = JsonNode.Parse(JsonSerializer.Serialize(body))!;

        node["id"] = id;

        return node;
    }

    private static object VariableSetBody(string name, int[] environmentIds) => new
    {
        name,
        ownerId = _world.Project.ProjectId,
        ownerType = (int)VariableSetOwnerType.Project,
        spaceId = SpaceId,
        variables = new[] { new { name = "Scoped", value = "v", type = 1, sortOrder = 1, scopes = environmentIds.Select(e => new { scopeType = (int)VariableScopeType.Environment, scopeValue = e.ToString() }).ToArray() } }
    };

    // The environments are split across an action's run-in and skip-in lists so both are written through the check.
    private static object StepBody(string name, int[] environmentIds) => new
    {
        name,
        stepType = "Action",
        condition = "Success",
        startTrigger = "StartAfterPrevious",
        packageRequirement = "LetSquidDecide",
        actions = new[] { new { name = "only", actionType = "Squid.Script", environments = environmentIds.Take(1).ToArray(), excludedEnvironments = environmentIds.Skip(1).ToArray() } }
    };

    private static int CreatedId(Kind kind, RoutingAnswer answer) => kind == Kind.VariableSet ? answer.Data!["variableSet"]!["id"]!.GetValue<int>() : answer.Data!["id"]!.GetValue<int>();

    private static string UniqueName(Kind kind) => $"same-space-{kind}-{Guid.NewGuid():N}".ToLowerInvariant();

    // ── Stored state ─────────────────────────────────────────────────────────

    // A record holding the own environments, plus the foreign ones written straight to the table as data stored before the rule.
    private Task<int> SeedAsync(Kind kind, int[] ownEnvironments, int[] storedForeignEnvironments) => kind == Kind.VariableSet ? SeedVariableSetAsync(ownEnvironments.Concat(storedForeignEnvironments).ToArray()) : SeedStepAsync(ownEnvironments, storedForeignEnvironments);

    private async Task<int> SeedVariableSetAsync(int[] environmentIds)
    {
        var set = new VariableSet { Name = UniqueName(Kind.VariableSet), OwnerType = VariableSetOwnerType.Project, OwnerId = _world.Project.ProjectId, SpaceId = SpaceId, Version = 1, RelatedDocumentIds = string.Empty };

        await _fixture.Run<IVariableDataProvider>(provider => provider.AddVariableSetAsync(set));

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var variable = new VariableEntity { VariableSetId = set.Id, Name = "Scoped", Value = "v", Type = VariableType.String, SortOrder = 1 };

            await repository.InsertAsync(variable);
            await unitOfWork.SaveChangesAsync();
            await repository.InsertAllAsync(environmentIds.Select(e => new VariableScope { VariableId = variable.Id, ScopeType = VariableScopeType.Environment, ScopeValue = e.ToString() }).ToList());
            await unitOfWork.SaveChangesAsync();
        });

        return set.Id;
    }

    private async Task<int> SeedStepAsync(int[] ownEnvironments, int[] storedForeignEnvironments)
    {
        var step = new CreateOrUpdateDeploymentStepModel { Name = UniqueName(Kind.Step), StepType = "Action", Condition = "Success", StartTrigger = "StartAfterPrevious", PackageRequirement = "LetSquidDecide", Actions = [new CreateOrUpdateDeploymentActionModel { Name = "only", ActionType = "Squid.Script", Environments = ownEnvironments.ToList() }] };

        var id = await _fixture.Run<IDeploymentStepService, int>(async service => (await service.CreateDeploymentStepAsync(new CreateDeploymentStepCommand { ProcessId = _world.Project.ProcessId, Step = step }, CancellationToken.None)).Data.Id);

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var actionId = await repository.QueryNoTracking<DeploymentAction>(a => a.StepId == id).Select(a => a.Id).SingleAsync();

            await repository.InsertAllAsync(storedForeignEnvironments.Select(e => new ActionExcludedEnvironment { ActionId = actionId, EnvironmentId = e }).ToList());
            await unitOfWork.SaveChangesAsync();
        });

        return id;
    }

    private Task<int[]> StoredEnvironmentIdsAsync(Kind kind, int id) => _fixture.Run<SquidDbContext, int[]>(async db => kind switch
    {
        Kind.VariableSet => (await (from scope in db.Set<VariableScope>().AsNoTracking() join variable in db.Set<VariableEntity>().AsNoTracking() on scope.VariableId equals variable.Id where variable.VariableSetId == id select scope.ScopeValue).ToListAsync()).Select(int.Parse).ToArray(),
        _ => await db.Set<ActionEnvironment>().AsNoTracking().Where(e => db.Set<DeploymentAction>().Any(a => a.Id == e.ActionId && a.StepId == id)).Select(e => e.EnvironmentId).Concat(db.Set<ActionExcludedEnvironment>().AsNoTracking().Where(e => db.Set<DeploymentAction>().Any(a => a.Id == e.ActionId && a.StepId == id)).Select(e => e.EnvironmentId)).ToArrayAsync()
    });

    private Task<int> CountByNameAsync(Kind kind, string name) => _fixture.Run<SquidDbContext, int>(db => kind == Kind.VariableSet ? db.Set<VariableSet>().CountAsync(v => v.Name == name) : db.Set<DeploymentStep>().CountAsync(s => s.Name == name));

    // ── World ────────────────────────────────────────────────────────────────

    private async Task<World> SeedWorldAsync()
    {
        var otherSpace = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var caller = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], SpaceId, otherSpace);
        var project = await PinnedProject.CreateAsync(_fixture, caller.Jwt, $"same-space-{Guid.NewGuid():N}");

        return new World(caller, project, await AddEnvironmentAsync(SpaceId), await AddEnvironmentAsync(otherSpace), await AddEnvironmentAsync(otherSpace));
    }

    private async Task<int> AddEnvironmentAsync(int spaceId)
    {
        var slug = $"same-space-{Guid.NewGuid():N}";
        var environment = new Environment { Name = slug, Slug = slug, SpaceId = spaceId, SortOrder = 0 };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(environment);
            await unitOfWork.SaveChangesAsync();
        });

        return environment.Id;
    }
}
