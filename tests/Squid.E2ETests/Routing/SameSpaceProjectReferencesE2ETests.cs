using System.Linq;
using System.Net;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the production API host (JWT and API-key authentication, MVC conventions and filters, the Mediator pipeline with space
/// membership, authorization and validation, the global exception filter) on a TestServer over a real, isolated Postgres database. A caller
/// who owns space 1 and a second space creates space-1 projects and channels whose project group, lifecycle, library variable sets or
/// project all live in the other space (authorization alone lets that through: every resource sits in a space the caller owns), and a system
/// administrator, whom authorization never limits by space, updates space-1 projects and channels to point at the other space. Each is
/// refused (legacy: HTTP 200 with envelope code 400; canonical: HTTP 400) naming only the kind and the ids, and nothing is written. References
/// of space 1 keep being accepted, and a record stored before the rule with a reference of another space keeps saving while it adds none.
/// </summary>
[Trait("Category", "E2E")]
public class SameSpaceProjectReferencesE2ETests : IClassFixture<ApiHostE2EFixture<SameSpaceProjectReferencesE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const int Missing = 987654;

    public enum Kind { Project, Channel }

    public enum Route { Legacy, Canonical }

    private sealed record SpaceRows(int Group, int Lifecycle, int LibrarySet, int Project);

    private sealed record World(RoutingCaller Owner, RoutingCaller Administrator, SpaceRows Own, SpaceRows Foreign, SpaceRows SecondForeign);

    private static World _world;

    private readonly ApiHostE2EFixture<SameSpaceProjectReferencesE2ETests> _fixture;

    public SameSpaceProjectReferencesE2ETests(ApiHostE2EFixture<SameSpaceProjectReferencesE2ETests> fixture)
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
    public async Task Create_ReferencingOnlyResourcesOfAnotherSpace_IsRefused_AndWritesNothing(Kind kind, Route route, Credential credential)
    {
        var name = UniqueName(kind);

        var answer = await SendCreateAsync(_world.Owner, kind, route, credential, name, _world.Foreign, _world.Foreign.Lifecycle);

        ShouldBeRefused(answer, route, kind == Kind.Project ? $"ProjectGroup {_world.Foreign.Group}" : $"Project {_world.Foreign.Project}");
        (await CountByNameAsync(kind, name)).ShouldBe(0, "a refused create must not leave a record behind");
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Create_ReferencingAMissingLifecycle_IsRefusedTheSameWay(Kind kind, Route route, Credential credential)
    {
        var answer = await SendCreateAsync(_world.Owner, kind, route, credential, UniqueName(kind), _world.Own, Missing);

        ShouldBeRefused(answer, route, $"Lifecycle {Missing}");
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Update_ByASystemAdministrator_AddingALifecycleOfAnotherSpace_IsRefused_AndKeepsTheStoredOne(Kind kind, Route route, Credential credential)
    {
        var id = await SeedAsync(kind, _world.Own);

        var answer = await SendUpdateAsync(_world.Administrator, kind, route, credential, id, _world.Own, _world.Foreign.Lifecycle);

        ShouldBeRefused(answer, route, $"Lifecycle {_world.Foreign.Lifecycle}");
        (await StoredLifecycleAsync(kind, id)).ShouldBe(_world.Own.Lifecycle);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task CreateAndUpdate_WithReferencesOfTheOwnSpace_StillSucceed(Kind kind, Route route, Credential credential)
    {
        var created = await SendCreateAsync(_world.Owner, kind, route, credential, UniqueName(kind), _world.Own, _world.Own.Lifecycle);
        var id = created.Data!["id"]!.GetValue<int>();

        var updated = await SendUpdateAsync(_world.Owner, kind, route, credential, id, _world.Own, _world.Own.Lifecycle);

        created.Code.ShouldBe(route == Route.Legacy ? 200 : 201, created.Raw);
        updated.Code.ShouldBe(200, updated.Raw);
        (await StoredLifecycleAsync(kind, updated.Data!["id"]!.GetValue<int>())).ShouldBe(_world.Own.Lifecycle);
    }

    // The legacy channel update adds the posted channel rather than saving the stored one, so only the canonical route keeps a stored channel.
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task StoredRecordAlreadyReferencingAnotherSpace_KeepsSaving_ButCannotSwitchToAnotherBadReference(Kind kind, Route route, Credential credential)
    {
        if (kind == Kind.Channel && route == Route.Legacy) return;

        var id = await SeedAsync(kind, _world.Own, _world.Foreign.Lifecycle);

        var kept = await SendUpdateAsync(_world.Administrator, kind, route, credential, id, _world.Own, _world.Foreign.Lifecycle);
        var switched = await SendUpdateAsync(_world.Administrator, kind, route, credential, id, _world.Own, _world.SecondForeign.Lifecycle);

        kept.Code.ShouldBe(200, kept.Raw);
        ShouldBeRefused(switched, route, $"Lifecycle {_world.SecondForeign.Lifecycle}");
        (await StoredLifecycleAsync(kind, id)).ShouldBe(_world.Foreign.Lifecycle);
    }

    // ── Assertions ───────────────────────────────────────────────────────────

    private static void ShouldBeRefused(RoutingAnswer answer, Route route, string kindAndIds)
    {
        answer.Status.ShouldBe(route == Route.Legacy ? HttpStatusCode.OK : HttpStatusCode.BadRequest, answer.Raw);
        answer.Code.ShouldBe(400, answer.Raw);
        answer.Body!["msg"]!.GetValue<string>().ShouldBe($"{kindAndIds} not found in space {SpaceId}");
    }

    // ── HTTP ─────────────────────────────────────────────────────────────────

    private Task<RoutingAnswer> SendCreateAsync(RoutingCaller caller, Kind kind, Route route, Credential credential, string name, SpaceRows references, int lifecycleId)
    {
        var path = route == Route.Legacy ? $"/api/{Segment(kind)}/create" : $"/api/v2/{Segment(kind)}";
        var model = Model(kind, name, references, lifecycleId);

        return caller.SendAsync(_fixture.Client, credential, HttpMethod.Post, path, kind == Kind.Project ? new { project = model } : new { channel = model });
    }

    private Task<RoutingAnswer> SendUpdateAsync(RoutingCaller caller, Kind kind, Route route, Credential credential, int id, SpaceRows references, int lifecycleId)
    {
        var (method, path) = route == Route.Legacy ? (HttpMethod.Post, $"/api/{Segment(kind)}/update") : (HttpMethod.Put, $"/api/v2/{Segment(kind)}/{id}");
        var model = Model(kind, UniqueName(kind), references, lifecycleId);

        return caller.SendAsync(_fixture.Client, credential, method, path, kind == Kind.Project ? new { id, project = model } : new { id, channel = model });
    }

    private static string Segment(Kind kind) => kind == Kind.Project ? "projects" : "channels";

    private static object Model(Kind kind, string name, SpaceRows references, int lifecycleId) => kind == Kind.Project
        ? new { name, slug = name, projectGroupId = references.Group, lifecycleId, includedLibraryVariableSetIds = new[] { references.LibrarySet }, json = "{}", spaceId = SpaceId }
        : new { name, slug = name, projectId = references.Project, lifecycleId, spaceId = SpaceId };

    private static string UniqueName(Kind kind) => $"same-space-{kind}-{Guid.NewGuid():N}".ToLowerInvariant();

    // ── Stored state ─────────────────────────────────────────────────────────

    private async Task<int> SeedAsync(Kind kind, SpaceRows references, int? lifecycleId = null)
    {
        if (kind == Kind.Project) return await AddProjectAsync(SpaceId, references.Group, lifecycleId ?? references.Lifecycle, references.LibrarySet);

        var name = UniqueName(kind);
        var channel = new Channel { Name = name, Slug = name, ProjectId = references.Project, LifecycleId = lifecycleId ?? references.Lifecycle, SpaceId = SpaceId };

        await InsertAsync(channel);

        return channel.Id;
    }

    private Task<int?> StoredLifecycleAsync(Kind kind, int id) => _fixture.Run<SquidDbContext, int?>(db => kind == Kind.Project
        ? db.Set<Project>().AsNoTracking().Where(p => p.Id == id).Select(p => (int?)p.LifecycleId).SingleAsync()
        : db.Set<Channel>().AsNoTracking().Where(c => c.Id == id).Select(c => c.LifecycleId).SingleAsync());

    private Task<int> CountByNameAsync(Kind kind, string name) => _fixture.Run<SquidDbContext, int>(db => kind == Kind.Project ? db.Set<Project>().CountAsync(p => p.Name == name) : db.Set<Channel>().CountAsync(c => c.Name == name));

    // ── World ────────────────────────────────────────────────────────────────

    private async Task<World> SeedWorldAsync()
    {
        var otherSpace = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], SpaceId, otherSpace);
        var administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);

        return new World(owner, new RoutingCaller(administrator.Jwt, administrator.ApiKey), await SeedSpaceAsync(SpaceId), await SeedSpaceAsync(otherSpace), await SeedSpaceAsync(otherSpace));
    }

    private async Task<SpaceRows> SeedSpaceAsync(int spaceId)
    {
        var slug = $"same-space-{Guid.NewGuid():N}";
        var group = new ProjectGroup { Name = slug, Slug = slug, Description = string.Empty, SpaceId = spaceId };
        var lifecycle = new Lifecycle { Name = slug, Slug = slug, SpaceId = spaceId };
        var librarySet = new LibraryVariableSet { Name = slug, ContentType = "Variables", Json = "{}", SpaceId = spaceId, Version = 1 };

        await InsertAsync(group);
        await InsertAsync(lifecycle);
        await InsertAsync(librarySet);

        return new SpaceRows(group.Id, lifecycle.Id, librarySet.Id, await AddProjectAsync(spaceId, group.Id, lifecycle.Id, librarySet.Id));
    }

    private async Task<int> AddProjectAsync(int spaceId, int groupId, int lifecycleId, int librarySetId)
    {
        var slug = $"same-space-project-{Guid.NewGuid():N}";
        var project = new Project { Name = slug, Slug = slug, ProjectGroupId = groupId, LifecycleId = lifecycleId, IncludedLibraryVariableSetIds = $"[{librarySetId}]", Json = "{}", SpaceId = spaceId };

        await InsertAsync(project);

        return project.Id;
    }

    private Task InsertAsync<TEntity>(TEntity row) where TEntity : class, IEntity => _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        await repository.InsertAsync(row);
        await unitOfWork.SaveChangesAsync();
    });
}
