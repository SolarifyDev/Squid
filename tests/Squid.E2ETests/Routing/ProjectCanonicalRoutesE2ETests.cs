using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Project;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: ProjectController's canonical and legacy routes over HTTP through the real API host (Program host builder + Startup:
/// JWT and API-key authentication, MVC conventions and filters, the Mediator pipeline with space membership, authorization, role scopes and
/// validation) on a TestServer over a real, isolated Postgres database. Callers hold real built-in roles through teams. Every canonical route
/// is driven with a JWT and with an API key; statuses are the real ones the domain produces (no project outcome is a conflict, so 409 is
/// covered by the rules' unit decision table).
/// </summary>
[Trait("Category", "E2E")]
public class ProjectCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<ProjectCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/projects";
    private const string DeprecationSince20261201 = "@1796083200";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<ProjectCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _owner;
    private RoutingCaller _viewer;
    private int _groupId;
    private int _lifecycleId;

    public ProjectCanonicalRoutesE2ETests(ApiHostE2EFixture<ProjectCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _viewer = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        (_groupId, _lifecycleId) = await SeedGroupAndLifecycleAsync(1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Create_Answers201_WithALocationThatReadsTheProject_AndTheLegacyEnvelope(Credential credential)
    {
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, new { project = Project("created") });
        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/projects/create", new { project = Project("created-legacy") });
        var id = canonical.Data!["id"]!.GetValue<int>();

        canonical.Status.ShouldBe(HttpStatusCode.Created);
        canonical.Code.ShouldBe(201);
        canonical.Header("Location").ShouldBe($"{Base}/{id}");
        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(200);
        legacy.Header("Location").ShouldBeNull();
        legacy.Data!.AsObject().Select(p => p.Key).ShouldBe(canonical.Data!.AsObject().Select(p => p.Key));

        var read = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, canonical.Header("Location"));

        read.Status.ShouldBe(HttpStatusCode.OK);
        read.Data!["name"]!.GetValue<string>().ShouldStartWith("created-");
        read.WithoutStatus().ShouldBe((await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/projects/detail/{id}")).WithoutStatus());
    }

    [Theory]
    [InlineData(Credential.Jwt, "GET", "")]
    [InlineData(Credential.ApiKey, "GET", "")]
    [InlineData(Credential.Jwt, "PUT", "")]
    [InlineData(Credential.ApiKey, "PUT", "")]
    [InlineData(Credential.Jwt, "DELETE", "")]
    [InlineData(Credential.ApiKey, "DELETE", "")]
    [InlineData(Credential.Jwt, "GET", "/deployment-settings")]
    [InlineData(Credential.ApiKey, "PUT", "/deployment-settings")]
    public async Task MissingProject_IsNotFound_OnEveryCanonicalSingleResourceRoute(Credential credential, string method, string suffix)
    {
        object body = method != "PUT" ? null : suffix == "" ? new { project = Project("missing") } : new { deploymentSettings = new { } };

        var answer = await _owner.SendAsync(_fixture.Client, credential, new HttpMethod(method), $"{Base}/{Missing}{suffix}", body);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldBe(404);
    }

    [Theory]
    [InlineData("GET", "/api/projects/detail/987654", null)]
    [InlineData("GET", "/api/projects/987654/deployment-settings", null)]
    [InlineData("POST", "/api/projects/delete", "{\"ids\":[987654]}")]
    public async Task MissingProject_OnLegacyRoutes_StillAnswersHttp200(string method, string path, string body)
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, body);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Code.ShouldBe(body == null ? 500 : 200);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Update_TheRouteIdWins_OverAConflictingBodyId(Credential credential)
    {
        var target = await CreateAsync("target");
        var bystander = await CreateAsync("bystander");

        var answer = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{target}", new { id = bystander, project = Project("renamed") });

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        answer.Data!["id"]!.GetValue<int>().ShouldBe(target);
        (await NameOfAsync(target)).ShouldStartWith("renamed-");
        (await NameOfAsync(bystander)).ShouldStartWith("bystander-", customMessage: "an id in the body must never redirect a canonical update");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Delete_TheRouteIdWins_OverQueryAndBodyIds(Credential credential)
    {
        var target = await CreateAsync("doomed");
        var bystander = await CreateAsync("kept");

        var answer = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Delete, $"{Base}/{target}?ids={bystander}", new { ids = new[] { bystander } });

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        (await ExistsAsync(target)).ShouldBeFalse();
        (await ExistsAsync(bystander)).ShouldBeTrue("an id in the query string or body must never redirect a canonical delete");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesTheSameProjectsTheLegacyListShows(Credential credential)
    {
        await CreateAsync("listed-a");
        await CreateAsync("listed-b");

        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/projects/list?pageIndex=1&pageSize=500&keyword=listed");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take=500&keyword=listed");
        var page = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?keyword=listed&skip=1&take=1");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data!["items"]!.AsArray().Select(n => n!.ToJsonString()).ShouldBe(legacy.Data!["projects"]!.AsArray().Select(n => n!.ToJsonString()), ignoreOrder: true);
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!["count"]!.GetValue<int>());
        page.Data!["items"]!.AsArray().Single()!.ToJsonString().ShouldBe(canonical.Data!["items"]![1]!.ToJsonString());
    }

    [Theory]
    [InlineData("take=0")]
    [InlineData("take=501")]
    [InlineData("skip=-1")]
    public async Task InvalidPaging_CanonicalAnswers400(string query)
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, $"{Base}?{query}");

        answer.Status.ShouldBe(HttpStatusCode.BadRequest);
        answer.Body!["fieldErrors"]!.AsArray().ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("/api/projects/create", HttpStatusCode.OK)]
    [InlineData(Base, HttpStatusCode.BadRequest)]
    public async Task InvalidCreate_LegacyAnswersHttp200_CanonicalAnswers400_WithTheSameEnvelope(string path, HttpStatusCode expected)
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, path, new { project = new { name = "", spaceId = 1 } });

        answer.Status.ShouldBe(expected);
        answer.Code.ShouldBe(400);
    }

    [Theory]
    [InlineData(Credential.Jwt, "POST", "/api/projects/create", "POST", Base)]
    [InlineData(Credential.ApiKey, "POST", "/api/projects/delete", "DELETE", Base + "/1")]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswers403_WithTheSameEnvelope(Credential credential, string legacyMethod, string legacyPath, string canonicalMethod, string canonicalPath)
    {
        object body = legacyMethod == "POST" && legacyPath.EndsWith("create") ? new { project = Project("denied") } : new { ids = new[] { 1 } };

        var legacy = await _viewer.SendAsync(_fixture.Client, credential, new HttpMethod(legacyMethod), legacyPath, body);
        var canonical = await _viewer.SendAsync(_fixture.Client, credential, new HttpMethod(canonicalMethod), canonicalPath, canonicalMethod == "POST" ? body : null);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task SubResources_AnswerWhatTheirLegacyRoutesAnswer(Credential credential)
    {
        var id = await CreateAsync("sub");
        var settings = new { deploymentSettings = new { transientDeploymentTargets = new { unavailableDeploymentTargets = 1, unhealthyDeploymentTargets = 1 } } };

        var saved = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{id}/deployment-settings", settings);

        saved.Status.ShouldBe(HttpStatusCode.OK, saved.Raw);

        foreach (var (canonical, legacy) in new[] { ($"{Base}/{id}/deployment-settings", $"/api/projects/{id}/deployment-settings"), ($"{Base}/{id}/progression", $"/api/projects/{id}/progression"), ("/api/v2/project-summaries", "/api/projects/summaries") })
        {
            var canonicalAnswer = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, canonical);
            var legacyAnswer = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, legacy);

            canonicalAnswer.Status.ShouldBe(HttpStatusCode.OK, canonical);
            canonicalAnswer.Raw.ShouldBe(legacyAnswer.Raw, canonical);
        }
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task CanonicalRoute_AcceptsARequestWithoutABody_TheMessageStartsEmpty(Credential credential)
    {
        var id = await CreateAsync("no-body");

        var reset = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{id}/deployment-settings");
        var create = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base);

        reset.Status.ShouldBe(HttpStatusCode.OK, reset.Raw);
        reset.Data!["transientDeploymentTargets"]!["unavailableDeploymentTargets"]!.GetValue<string>().ShouldBe("FailDeployment");
        create.Status.ShouldBe(HttpStatusCode.BadRequest, create.Raw);
        create.Body!["fieldErrors"]!.AsArray().Select(e => e!["field"]!.GetValue<string>()).ShouldContain("Project", customMessage: "the empty message reached the pipeline's validation, not a model-binding rejection");
    }

    [Theory]
    [InlineData("POST", "/api/projects/create", "</api/v2/projects>")]
    [InlineData("POST", "/api/projects/update", "</api/v2/projects>")]
    [InlineData("POST", "/api/projects/delete", "</api/v2/projects>")]
    [InlineData("GET", "/api/projects/list", "</api/v2/projects>")]
    [InlineData("GET", "/api/projects/detail/987654", "</api/v2/projects/987654>")]
    [InlineData("GET", "/api/projects/987654/deployment-settings", "</api/v2/projects/987654/deployment-settings>")]
    [InlineData("POST", "/api/projects/987654/deployment-settings", "</api/v2/projects/987654/deployment-settings>")]
    [InlineData("GET", "/api/projects/summaries", "</api/v2/project-summaries>")]
    [InlineData("GET", "/api/projects/987654/progression", "</api/v2/projects/987654/progression>")]
    public async Task EveryLegacyRoute_AdvertisesDeprecationAndItsSuccessor(string method, string path, string successor)
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method == "POST" ? "{}" : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe(DeprecationSince20261201);
        answer.Header("Link").ShouldBe($"{successor}; rel=\"successor-version\"");
    }

    [Fact]
    public async Task CanonicalRoutes_AdvertiseNoDeprecation()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Base);

        answer.Header("Deprecation").ShouldBeNull();
        answer.Header("Link").ShouldBeNull();
    }

    [Fact]
    public async Task CanonicalList_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var caller = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1, spaceB);

        var violations = await SpaceIsolation.ViolationsAsync(_fixture.Client, caller.Jwt, new SpaceScopedList(Base, CreateInSpaceAsync), (1, spaceB));

        violations.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task ProjectScopedCaller_CanonicalListShowsOnlyInScopeProjects(Credential credential)
    {
        var inScope = await CreateAsync("in-scope");
        var outOfScope = await CreateAsync("out-of-scope");
        var scoped = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [inScope], 1);

        var answer = await scoped.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take=500");
        var ids = answer.Data!["items"]!.AsArray().Select(n => n!["id"]!.GetValue<int>()).ToList();

        ids.ShouldBe([inScope]);
        ids.ShouldNotContain(outOfScope);
        answer.Data!["totalCount"]!.GetValue<int>().ShouldBe(1);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private object Project(string name) => new { name = $"{name}-{Guid.NewGuid():N}", slug = $"{name}-{Guid.NewGuid():N}", projectGroupId = _groupId, lifecycleId = _lifecycleId, json = "{}", spaceId = 1 };

    private async Task<int> CreateAsync(string name) => (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { project = Project(name) })).Data!["id"]!.GetValue<int>();

    private async Task<int> CreateInSpaceAsync(int spaceId)
    {
        var (groupId, lifecycleId) = await SeedGroupAndLifecycleAsync(spaceId);
        var project = new Project { Name = $"iso-{Guid.NewGuid():N}", Slug = $"iso-{Guid.NewGuid():N}", ProjectGroupId = groupId, LifecycleId = lifecycleId, Json = string.Empty, IncludedLibraryVariableSetIds = "[]", SpaceId = spaceId, LastModifiedDate = DateTimeOffset.UtcNow };

        await _fixture.Run<IProjectDataProvider>(provider => provider.AddProjectAsync(project));

        return project.Id;
    }

    private async Task<(int GroupId, int LifecycleId)> SeedGroupAndLifecycleAsync(int spaceId)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var group = new ProjectGroup { Name = $"group-{suffix}", Slug = $"group-{suffix}", Description = string.Empty, SpaceId = spaceId };
        var lifecycle = new Lifecycle { Name = $"lifecycle-{suffix}", Slug = $"lifecycle-{suffix}", SpaceId = spaceId };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(group);
            await repository.InsertAsync(lifecycle);
            await unitOfWork.SaveChangesAsync();
        });

        return (group.Id, lifecycle.Id);
    }

    private Task<string> NameOfAsync(int id) => _fixture.Run<IProjectDataProvider, string>(async provider => (await provider.GetProjectByIdAsync(id)).Name);

    private Task<bool> ExistsAsync(int id) => _fixture.Run<IProjectDataProvider, bool>(async provider => (await provider.GetProjectsAsync([id])).Count == 1);
}
