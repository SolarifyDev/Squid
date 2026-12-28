using System.Net;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Requests;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: ServerTaskController's canonical routes over HTTP through the real API host (authentication, MVC conventions and filters,
/// the Mediator pipeline with authorization, role scopes and validation) on a TestServer over a real, isolated Postgres database and Redis,
/// against tasks real deployments queued (the job server is removed, so they stay Pending), by JWT and by API key. Task messages are
/// authorized in the space of the task they name, so every route is called with and without <c>X-Space-Id</c>. Proves the canonical
/// routes carry the legacy bodies, cost the polled reads exactly the SQL commands the legacy routes cost (counted from EF's diagnostic
/// events), answer real statuses (403, 404 also for a missing task on the single read, 400, 409 for an invalid state transition), keep the route id, and narrow to project scope.
/// </summary>
[Trait("Category", "E2E")]
public class ServerTaskCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<ServerTaskCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string DeprecationSince20261201 = "@1796083200";

    private readonly ApiHostE2EFixture<ServerTaskCanonicalRoutesE2ETests> _fixture;
    private readonly DeliveryApi _api;

    private DeliveryCaller _administrator;
    private DeliveryCaller _viewer;
    private DeliveryWorld _world;
    private int _releaseId;

    public ServerTaskCanonicalRoutesE2ETests(ApiHostE2EFixture<ServerTaskCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        _viewer = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, null);
        _world = await DeliverySeed.CreateAsync(_fixture, $"task-{Guid.NewGuid():N}");
        _releaseId = await CreateReleaseAsync(_world);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("/api/v2/tasks/{0}", "/api/tasks/{0}", Credential.Jwt)]
    [InlineData("/api/v2/tasks/{0}/details", "/api/tasks/{0}/details", Credential.ApiKey)]
    [InlineData("/api/v2/tasks/{0}/details?verbose=true&tail=3", "/api/tasks/{0}/details?verbose=true&tail=3", Credential.Jwt)]
    [InlineData("/api/v2/tasks/{0}/logs?afterSequenceNumber=0&take=10", "/api/tasks/{0}/logs?afterSequenceNumber=0&take=10", Credential.ApiKey)]
    [InlineData("/api/v2/tasks/{0}/nodes/1/logs?take=10", "/api/tasks/{0}/nodes/1/logs?take=10", Credential.Jwt)]
    public async Task Reads_CarryTheLegacyBody_WithAndWithoutASpaceHeader(string canonicalPath, string legacyPath, Credential credential)
    {
        var taskId = await DeployAsync(_releaseId);

        var legacy = await _api.SendAsync(_administrator, credential, 1, HttpMethod.Get, string.Format(legacyPath, taskId));
        var withSpace = await _api.SendAsync(_administrator, credential, 1, HttpMethod.Get, string.Format(canonicalPath, taskId));
        var withoutSpace = await _api.SendAsync(_administrator, credential, null, HttpMethod.Get, string.Format(canonicalPath, taskId));

        withSpace.Status.ShouldBe(HttpStatusCode.OK);
        withSpace.Raw.ShouldBe(legacy.Raw);
        withoutSpace.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("/api/v2/tasks/{0}/logs", "/api/tasks/{0}/logs")]
    [InlineData("/api/v2/tasks/{0}/details", "/api/tasks/{0}/details")]
    public async Task PolledReads_SendExactlyTheSqlCommandsOfTheLegacyRoute(string canonicalPath, string legacyPath)
    {
        var taskId = await DeployAsync(_releaseId);
        var database = await _fixture.Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetDbConnection().Database));

        await _api.GetAsync(_administrator, string.Format(legacyPath, taskId));

        var legacy = await CountCommandsAsync(database, string.Format(legacyPath, taskId));
        var canonical = await CountCommandsAsync(database, string.Format(canonicalPath, taskId));

        legacy.ShouldBeGreaterThan(0, "the counter must see the legacy read's queries, or the comparison proves nothing");
        canonical.ShouldBe(legacy, "the UI polls this read every second; the canonical route must not add a query");
    }

    [Fact]
    public async Task CountedCommands_LeaveOutWhatTheHostReadsOnItsOwn()
    {
        var database = await _fixture.Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetDbConnection().Database));
        using var counter = new SqlCommandCounter(database);

        await _fixture.Run<SquidDbContext>(db => db.Set<ServerTask>().AnyAsync());

        counter.Count.ShouldBe(0, "a read outside a request fell into the count of the reads above now and then");
    }

    [Fact]
    public async Task MissingTask_Answers404_OnTheSingleRead_AndTheActions()
    {
        var read = await _api.GetAsync(_administrator, "/api/v2/tasks/987654");
        var cancellation = await _api.PostAsync(_administrator, "/api/v2/tasks/987654/cancellation");
        var forced = await _api.PostAsync(_administrator, "/api/v2/tasks/987654/forced-cancellation");
        var resumption = await _api.PostAsync(_administrator, "/api/v2/tasks/987654/resumption");

        new[] { read, cancellation, forced, resumption }.ShouldAllBe(r => r.Status == HttpStatusCode.NotFound && r.Code == 404);
        read.Body!["msg"]!.GetValue<string>().ShouldBe("Not found");
    }

    [Fact]
    public async Task Cancellation_CancelsTheTask_ThenAnInvalidTransitionAnswers409()
    {
        var taskId = await DeployAsync(_releaseId);

        var cancelled = await _api.SendAsync(_administrator, Credential.ApiKey, null, HttpMethod.Post, $"/api/v2/tasks/{taskId}/cancellation");
        var again = await _api.PostAsync(_administrator, $"/api/v2/tasks/{taskId}/cancellation");
        var resumed = await _api.PostAsync(_administrator, $"/api/v2/tasks/{taskId}/resumption");
        var task = await _api.GetAsync(_administrator, $"/api/v2/tasks/{taskId}");

        cancelled.Status.ShouldBe(HttpStatusCode.OK);
        task.Data!["state"]!.GetValue<string>().ShouldBe("Cancelled");
        again.Status.ShouldBe(HttpStatusCode.Conflict, "an invalid state transition is a conflict on the canonical route (legacy keeps 500, pinned)");
        again.Code.ShouldBe(409);
        resumed.Status.ShouldBe(HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData("POST", "/api/v2/tasks/{0}/cancellation", "TaskCancel")]
    [InlineData("POST", "/api/v2/tasks/{0}/forced-cancellation", "TaskCancel")]
    [InlineData("POST", "/api/v2/tasks/{0}/resumption", "TaskCreate")]
    public async Task PermissionDenied_Answers403(string method, string path, string permission)
    {
        var taskId = await DeployAsync(_releaseId);

        var response = await _api.SendAsync(_viewer, Credential.Jwt, null, new HttpMethod(method), string.Format(path, taskId));

        response.Status.ShouldBe(HttpStatusCode.Forbidden);
        response.Body!["missingPermission"]!.GetValue<string>().ShouldBe(permission);
    }

    [Fact]
    public async Task ASpaceRole_ReadsTheTasksOfItsSpace_AsOnTheLegacyRoutes()
    {
        var spaceOwner = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var taskId = await DeployAsync(_releaseId);

        var canonical = await _api.GetAsync(spaceOwner, $"/api/v2/tasks/{taskId}/logs");
        var legacy = await _api.GetAsync(spaceOwner, $"/api/tasks/{taskId}/logs");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Fact]
    public async Task List_PagesTheTasksTheLegacyListShows_WithAndWithoutASpaceHeader()
    {
        await DeployAsync(_releaseId);
        await DeployAsync(_releaseId);
        await DeployAsync(_releaseId);

        var legacy = await _api.GetAsync(_administrator, $"/api/tasks?projectId={_world.ProjectId}&pageSize=50");
        var canonical = await _api.GetAsync(_administrator, $"/api/v2/tasks?projectId={_world.ProjectId}&take={PagedRequest.MaxTake}");
        var withoutSpace = await _api.GetAsync(_administrator, $"/api/v2/tasks?projectId={_world.ProjectId}&take={PagedRequest.MaxTake}", spaceId: null);
        var page = await _api.GetAsync(_administrator, $"/api/v2/tasks?projectId={_world.ProjectId}&skip=1&take=1");

        canonical.Data!["items"]!.AsArray().Select(Id).ShouldBe(legacy.Data!["items"]!.AsArray().Select(Id));
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!["totalCount"]!.GetValue<int>());
        withoutSpace.Raw.ShouldBe(canonical.Raw);
        page.Data!["items"]!.AsArray().Single()!["id"]!.GetValue<int>().ShouldBe(Id(canonical.Data!["items"]![1]));
    }

    [Theory]
    [InlineData("take=0")]
    [InlineData("skip=-1")]
    public async Task List_InvalidPaging_Answers400(string query)
    {
        var response = await _api.GetAsync(_administrator, $"/api/v2/tasks?projectId={_world.ProjectId}&{query}");

        response.Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ProjectScopedCaller_ReadsItsProjectsTasks_AndIsRefusedOthers()
    {
        var other = await DeliverySeed.CreateAsync(_fixture, $"task-other-{Guid.NewGuid():N}");
        var otherTask = await DeployAsync(await CreateReleaseAsync(other), other.EnvironmentId);
        var ownTask = await DeployAsync(_releaseId);
        var scoped = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, null, other.ProjectId);

        var inScopeList = await _api.GetAsync(scoped, $"/api/v2/tasks?projectId={other.ProjectId}");
        var outOfScopeList = await _api.GetAsync(scoped, $"/api/v2/tasks?projectId={_world.ProjectId}");
        var outOfScopeTask = await _api.GetAsync(scoped, $"/api/v2/tasks/{ownTask}");

        inScopeList.Data!["items"]!.AsArray().Select(Id).ShouldBe([otherTask]);
        outOfScopeList.Status.ShouldBe(HttpStatusCode.Forbidden);
        outOfScopeTask.Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Read_TheRouteIdWins_OverTheQueryId()
    {
        var first = await DeployAsync(_releaseId);
        var second = await DeployAsync(_releaseId);

        var response = await _api.GetAsync(_administrator, $"/api/v2/tasks/{first}?taskId={second}");

        Id(response.Data).ShouldBe(first);
    }

    [Theory]
    [InlineData("GET", "/api/tasks/{0}", true, "/api/v2/tasks/{0}")]
    [InlineData("GET", "/api/v2/tasks/{0}", false, null)]
    [InlineData("GET", "/api/tasks/{0}/logs", true, "/api/v2/tasks/{0}/logs")]
    [InlineData("POST", "/api/tasks/987654/cancel", true, "/api/v2/tasks/987654/cancellation")]
    [InlineData("GET", "/api/v2/tasks/{0}/logs", false, null)]
    public async Task OnlyLegacyRoutes_AdvertiseDeprecationAndTheirSuccessor(string method, string path, bool legacy, string successor)
    {
        var taskId = await DeployAsync(_releaseId);

        var response = await _api.SendAsync(_administrator, Credential.Jwt, null, new HttpMethod(method), string.Format(path, taskId));

        response.Header("Deprecation").ShouldBe(legacy ? DeprecationSince20261201 : null);
        response.Header("Link").ShouldBe(legacy ? $"<{string.Format(successor, taskId)}>; rel=\"successor-version\"" : null);
    }

    private static int Id(System.Text.Json.Nodes.JsonNode node) => node!["id"]!.GetValue<int>();

    private async Task<int> CountCommandsAsync(string database, string path)
    {
        using var counter = new SqlCommandCounter(database);

        var response = await _api.GetAsync(_administrator, path);

        response.Status.ShouldBe(HttpStatusCode.OK);

        return counter.Count;
    }

    private async Task<int> CreateReleaseAsync(DeliveryWorld world)
    {
        var release = await _api.PostAsync(_administrator, "/api/v2/releases", new { version = "1.0.0", projectId = world.ProjectId, channelId = world.ChannelId });

        return release.Data!["id"]!.GetValue<int>();
    }

    private async Task<int> DeployAsync(int releaseId, int? environmentId = null)
    {
        var created = await _api.PostAsync(_administrator, "/api/v2/deployments", new { releaseId, environmentId = environmentId ?? _world.EnvironmentId });

        return created.Data?["taskId"]?.GetValue<int>() ?? throw new InvalidOperationException($"deployment was not created: {created.Raw}");
    }
}
