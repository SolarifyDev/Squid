using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.ProjectGroup;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: ProjectGroupController's canonical and legacy routes over HTTP through the real API host (JWT and API-key authentication,
/// MVC conventions and filters, the Mediator pipeline with space membership, authorization, role scopes and validation) on a TestServer over
/// a real, isolated Postgres database, with callers holding real built-in roles through teams. No project group outcome is a conflict, so 409
/// is covered by the rules' unit decision table.
/// </summary>
[Trait("Category", "E2E")]
public class ProjectGroupCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<ProjectGroupCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/project-groups";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<ProjectGroupCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _owner;
    private RoutingCaller _viewer;

    public ProjectGroupCanonicalRoutesE2ETests(ApiHostE2EFixture<ProjectGroupCanonicalRoutesE2ETests> fixture)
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
    public async Task Create_Answers201_WithALocationThatReadsTheGroup(Credential credential)
    {
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, new { projectGroup = Group("created") });
        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/project-groups/create", new { projectGroup = Group("created-legacy") });
        var id = canonical.Data!["id"]!.GetValue<int>();

        canonical.Status.ShouldBe(HttpStatusCode.Created);
        canonical.Header("Location").ShouldBe($"{Base}/{id}");
        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Data!.AsObject().Select(p => p.Key).ShouldBe(canonical.Data!.AsObject().Select(p => p.Key));

        var read = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, canonical.Header("Location"));

        read.Status.ShouldBe(HttpStatusCode.OK);
        ServerTimestamps.AtStoredPrecision(read.Data!).ShouldBe(ServerTimestamps.AtStoredPrecision(canonical.Data!));
    }

    [Theory]
    [InlineData(Credential.Jwt, "GET")]
    [InlineData(Credential.ApiKey, "GET")]
    [InlineData(Credential.Jwt, "PUT")]
    [InlineData(Credential.ApiKey, "PUT")]
    [InlineData(Credential.Jwt, "DELETE")]
    [InlineData(Credential.ApiKey, "DELETE")]
    public async Task MissingGroup_IsNotFound(Credential credential, string method)
    {
        var answer = await _owner.SendAsync(_fixture.Client, credential, new HttpMethod(method), $"{Base}/{Missing}", method == "PUT" ? new { projectGroup = Group("missing") } : null);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldBe(404);
    }

    [Fact]
    public async Task AnotherSpacesGroup_IsNotFound_ByTheCanonicalRead()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var foreign = await CreateInSpaceAsync(spaceB);

        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{foreign}");

        answer.Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task UpdateAndDelete_TheRouteIdWins_OverBodyAndQueryIds(Credential credential)
    {
        var target = await CreateAsync("target");
        var bystander = await CreateAsync("bystander");

        var updated = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{target}", new { id = bystander, projectGroup = new { id = bystander, name = "renamed", description = "e2e", spaceId = 1 } });
        var deleted = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Delete, $"{Base}/{target}?ids={bystander}");

        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        updated.Data!["id"]!.GetValue<int>().ShouldBe(target);
        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        (await GroupAsync(target)).ShouldBeNull();
        (await GroupAsync(bystander))!.Name.ShouldStartWith("bystander-");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesTheSameGroupsTheLegacyListShows(Credential credential)
    {
        await CreateAsync("listed");

        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/project-groups/list?pageIndex=1&pageSize=500");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take=500");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data!["items"]!.AsArray().Select(n => n!.ToJsonString()).ShouldBe(legacy.Data!["projectGroups"]!.AsArray().Select(n => n!.ToJsonString()), ignoreOrder: true);
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!["count"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswers403_WithTheSameEnvelope(Credential credential)
    {
        var legacy = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/project-groups/delete", new { ids = new[] { 1 } });
        var canonical = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Delete, $"{Base}/1");

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("POST", "/api/project-groups/create")]
    [InlineData("POST", "/api/project-groups/update")]
    [InlineData("POST", "/api/project-groups/delete")]
    [InlineData("GET", "/api/project-groups/list")]
    public async Task EveryLegacyRoute_AdvertisesDeprecationAndItsSuccessor(string method, string path)
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method == "POST" ? "{}" : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe("@1796083200");
        answer.Header("Link").ShouldBe($"<{Base}>; rel=\"successor-version\"");
    }

    [Fact]
    public async Task CanonicalList_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var caller = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1, spaceB);

        (await SpaceIsolation.ViolationsAsync(_fixture.Client, caller.Jwt, new SpaceScopedList(Base, CreateInSpaceAsync), (1, spaceB))).ShouldBeEmpty();
    }

    private static object Group(string name) => new { name = $"{name}-{Guid.NewGuid():N}", description = "e2e", spaceId = 1 };

    private async Task<int> CreateAsync(string name) => (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { projectGroup = Group(name) })).Data!["id"]!.GetValue<int>();

    private async Task<int> CreateInSpaceAsync(int spaceId)
    {
        var group = new ProjectGroup { Name = $"iso-{Guid.NewGuid():N}", Slug = $"iso-{Guid.NewGuid():N}", Description = string.Empty, SpaceId = spaceId };

        await _fixture.Run<IProjectGroupDataProvider>(provider => provider.AddAsync(group));

        return group.Id;
    }

    private Task<ProjectGroup> GroupAsync(int id) => _fixture.Run<IProjectGroupDataProvider, ProjectGroup>(provider => provider.GetByIdAsync(id));
}
