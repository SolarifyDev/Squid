using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: LifeCycleController's canonical and legacy routes over HTTP through the real API host (JWT and API-key authentication, MVC
/// conventions and filters, the Mediator pipeline with space membership, authorization and validation) on a TestServer over a real, isolated
/// Postgres database, with callers holding real built-in roles through teams. Lifecycles are space-level resources, so a project-scoped caller
/// sees all of them. The create answers its lifecycle nested (<c>{ lifecyclePhase: { lifecycle: { id } } }</c>), so the Location is read
/// from that nested id. No lifecycle outcome is a conflict.
/// </summary>
[Trait("Category", "E2E")]
public class LifeCycleCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<LifeCycleCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/lifecycles";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<LifeCycleCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _owner;
    private RoutingCaller _viewer;

    public LifeCycleCanonicalRoutesE2ETests(ApiHostE2EFixture<LifeCycleCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _viewer = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Create_Answers201_WithALocationReadFromTheNestedLifecycle(Credential credential)
    {
        var created = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, Lifecycle("created"));
        var id = created.Data!["lifecyclePhase"]!["lifecycle"]!["id"]!.GetValue<int>();

        created.Status.ShouldBe(HttpStatusCode.Created, created.Raw);
        created.Code.ShouldBe(201);
        created.Header("Location").ShouldBe($"{Base}/{id}");

        var read = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, created.Header("Location"));

        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        ServerTimestamps.AtStoredPrecision(read.Data!).ShouldBe(ServerTimestamps.AtStoredPrecision(created.Data!["lifecyclePhase"]!));
    }

    [Theory]
    [InlineData(Credential.Jwt, "GET")]
    [InlineData(Credential.ApiKey, "GET")]
    [InlineData(Credential.Jwt, "PUT")]
    [InlineData(Credential.ApiKey, "PUT")]
    [InlineData(Credential.Jwt, "DELETE")]
    [InlineData(Credential.ApiKey, "DELETE")]
    public async Task MissingLifecycle_IsNotFound(Credential credential, string method)
    {
        var answer = await _owner.SendAsync(_fixture.Client, credential, new HttpMethod(method), $"{Base}/{Missing}", method == "PUT" ? Lifecycle("missing") : null);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldBe(404);
    }

    [Fact]
    public async Task MissingLifecycle_OnTheLegacyUpdate_StillAnswersHttp200WithTheNullEntityError()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/lifecycles/update", new { id = Missing, lifecyclePhase = LifecycleModel("missing") });

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Code.ShouldBe(500);
        answer.Body!["msg"]!.GetValue<string>().ShouldBe("Value cannot be null. (Parameter 'entity')");
    }

    [Fact]
    public async Task LifecycleOfAnotherSpace_IsNotFound()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var foreign = await CreateInSpaceAsync(spaceB);

        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{foreign}");

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task UpdateAndDelete_TheRouteIdWins_OverBodyAndQueryIds(Credential credential)
    {
        var target = await CreateAsync("target");
        var bystander = await CreateAsync("bystander");

        var updated = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{target}", new { id = bystander, lifecyclePhase = LifecycleModel("renamed") });
        var deleted = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Delete, $"{Base}/{target}?ids={bystander}");

        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        updated.Data!["lifecyclePhase"]!["lifecycle"]!["id"]!.GetValue<int>().ShouldBe(target);
        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        (await LifecycleAsync(target)).ShouldBeNull();
        (await LifecycleAsync(bystander))!.Name.ShouldStartWith("bystander-");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesTheSameLifecyclesTheLegacyListShows(Credential credential)
    {
        await CreateAsync("listed");

        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/lifecycles/list?pageIndex=1&pageSize=500");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take=500");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data!["items"]!.AsArray().Select(n => n!.ToJsonString()).ShouldBe(legacy.Data!["lifeCycles"]!.AsArray().Select(n => n!.ToJsonString()), ignoreOrder: true);
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!["count"]!.GetValue<int>());
    }

    [Fact]
    public async Task List_WithAnInvalidPage_IsABadRequest()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?skip=-1");

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswers403_WithTheSameEnvelope(Credential credential)
    {
        var body = Lifecycle("denied");

        var legacy = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/lifecycles/create", body);
        var canonical = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("POST", "/api/lifecycles/create")]
    [InlineData("POST", "/api/lifecycles/update")]
    [InlineData("POST", "/api/lifecycles/delete")]
    [InlineData("GET", "/api/lifecycles/list")]
    public async Task EveryLegacyRoute_AdvertisesDeprecationAndItsSuccessor(string method, string path)
    {
        var answer = await _viewer.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method == "POST" ? "{}" : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe("@1796083200");
        answer.Header("Link").ShouldBe($"<{Base}>; rel=\"successor-version\"");
    }

    // SpaceIsolation reads an item's top-level id; a lifecycle item carries it one level down (items[].lifecycle.id), so the same check is spelled out here.
    [Fact]
    public async Task CanonicalList_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var caller = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1, spaceB);
        var inA = await CreateInSpaceAsync(1);
        var inB = await CreateInSpaceAsync(spaceB);

        var listedInA = await ListedIdsAsync(caller, 1);
        var listedInB = await ListedIdsAsync(caller, spaceB);

        listedInA.ShouldContain(inA);
        listedInA.ShouldNotContain(inB);
        listedInB.ShouldContain(inB);
        listedInB.ShouldNotContain(inA);
    }

    [Fact]
    public async Task CanonicalList_ShowsAProjectScopedCallerEveryLifecycleOfTheSpace()
    {
        await CreateAsync("shared");
        var project = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"scope-{Guid.NewGuid():N}");
        var scoped = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [project.ProjectId], 1);

        var unscoped = await _viewer.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?take=500");
        var answer = await scoped.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?take=500");

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        answer.Data!.ToJsonString().ShouldBe(unscoped.Data!.ToJsonString());
    }

    private static object Lifecycle(string name) => new { lifecyclePhase = LifecycleModel(name) };

    private static object LifecycleModel(string name) => new { lifecycle = new { name = $"{name}-{Guid.NewGuid():N}", slug = $"{name}-{Guid.NewGuid():N}", spaceId = 1 }, phases = new[] { new { name = "only", sortOrder = 1 } } };

    private async Task<int> CreateAsync(string name) => (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, Lifecycle(name))).Data!["lifecyclePhase"]!["lifecycle"]!["id"]!.GetValue<int>();

    // A lifecycle is listed only with a phase, so each one seeded for the isolation check gets one.
    private async Task<int> CreateInSpaceAsync(int spaceId)
    {
        var lifecycle = new Lifecycle { Name = $"iso-{Guid.NewGuid():N}", Slug = $"iso-{Guid.NewGuid():N}", SpaceId = spaceId };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(lifecycle).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
            await repository.InsertAsync(new LifecyclePhase { LifecycleId = lifecycle.Id, Name = "only", SortOrder = 1 }).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        });

        return lifecycle.Id;
    }

    private async Task<List<int>> ListedIdsAsync(RoutingCaller caller, int spaceId)
    {
        var answer = await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?take=500", spaceId: spaceId);

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);

        return answer.Data!["items"]!.AsArray().Select(n => n!["lifecycle"]!["id"]!.GetValue<int>()).ToList();
    }

    private Task<Lifecycle> LifecycleAsync(int id) => _fixture.Run<ILifeCycleDataProvider, Lifecycle>(provider => provider.GetLifecycleByIdAsync(id, CancellationToken.None));
}
