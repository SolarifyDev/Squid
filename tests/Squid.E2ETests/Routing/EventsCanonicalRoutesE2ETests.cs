using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums.Events;
using Squid.Message.Requests;
using Xunit;
using EventEntity = Squid.Core.Persistence.Entities.Events.Event;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: EventsController's canonical list over HTTP through the real API host (authentication, MVC conventions and filters, the
/// Mediator pipeline with space membership, authorization, role scopes and validation) on a TestServer over a real, isolated Postgres
/// database and Redis, reading events the real SaveChanges audit recorded and events seeded into two spaces, by JWT and by API key. Proves
/// the paged list shows what the legacy feed shows with the same filters, keeps to the request space and the caller's project scope,
/// refuses a request without a space and invalid paging, offers no write route, and that only the legacy route advertises its successor.
/// </summary>
[Trait("Category", "E2E")]
public class EventsCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<EventsCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string DeprecationSince20261201 = "@1796083200";

    private readonly ApiHostE2EFixture<EventsCanonicalRoutesE2ETests> _fixture;
    private readonly DeliveryApi _api;

    private DeliveryCaller _owner;
    private DeliveryWorld _world;

    public EventsCanonicalRoutesE2ETests(ApiHostE2EFixture<EventsCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        _owner = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        _world = await DeliverySeed.CreateAsync(_fixture, $"evt-{Guid.NewGuid():N}");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt, "projectId={0}")]
    [InlineData(Credential.ApiKey, "projectId={0}&documentType=Channel")]
    [InlineData(Credential.Jwt, "environmentId={1}")]
    public async Task List_ShowsTheEventsTheLegacyFeedShows_WithTheSameFilters(Credential credential, string filter)
    {
        var query = string.Format(filter, _world.ProjectId, _world.EnvironmentId);

        var legacy = await _api.SendAsync(_owner, credential, 1, HttpMethod.Get, $"/api/events/list?{query}&take=100");
        var canonical = await _api.SendAsync(_owner, credential, 1, HttpMethod.Get, $"/api/v2/events?{query}&take={PagedRequest.MaxTake}");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Data!["events"]!.AsArray().ShouldNotBeEmpty();
        canonical.Data!["items"]!.ToJsonString().ShouldBe(legacy.Data!["events"]!.ToJsonString());
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!["events"]!.AsArray().Count);
    }

    [Fact]
    public async Task List_PagesNewestFirst_AndKeepsTheOlderThanFilter()
    {
        var ids = new[] { await RecordAsync(1, _world.ProjectId), await RecordAsync(1, _world.ProjectId), await RecordAsync(1, _world.ProjectId) };

        var page = await _api.GetAsync(_owner, $"/api/v2/events?projectId={_world.ProjectId}&skip=1&take=1");
        var older = await _api.GetAsync(_owner, $"/api/v2/events?projectId={_world.ProjectId}&beforeId={ids[2]}&take=2");

        IdsOf(page).ShouldBe([ids[1]]);
        IdsOf(older).ShouldBe([ids[1], ids[0]]);
    }

    [Fact]
    public async Task List_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1, spaceB);

        var violations = await SpaceIsolation.ViolationsAsync(_fixture.Client, jwt, new SpaceScopedList("/api/v2/events", async spaceId => (int)await RecordAsync(spaceId, null)), (1, spaceB));

        violations.ShouldBeEmpty();
    }

    [Fact]
    public async Task List_ShowsAProjectScopedCaller_OnlyItsProjectsEvents()
    {
        var other = await DeliverySeed.CreateAsync(_fixture, $"evt-other-{Guid.NewGuid():N}");
        var scoped = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, 1, other.ProjectId);

        var all = await _api.GetAsync(_owner, $"/api/v2/events?take={PagedRequest.MaxTake}");
        var narrowed = await _api.GetAsync(scoped, $"/api/v2/events?take={PagedRequest.MaxTake}");

        ProjectsOf(all).ShouldContain(_world.ProjectId);
        ProjectsOf(narrowed).ShouldContain(other.ProjectId);
        ProjectsOf(narrowed).ShouldNotContain(_world.ProjectId);
    }

    [Theory]
    [InlineData("take=0", HttpStatusCode.BadRequest, 1)]
    [InlineData("take=501", HttpStatusCode.BadRequest, 1)]
    [InlineData("", HttpStatusCode.Forbidden, null)]
    public async Task List_RefusesInvalidPaging_AndARequestWithoutASpace(string query, HttpStatusCode expected, int? spaceId)
    {
        var response = await _api.SendAsync(_owner, Credential.Jwt, spaceId, HttpMethod.Get, $"/api/v2/events?{query}");

        response.Status.ShouldBe(expected);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task Events_AreAppendOnly_NoWriteRouteExists(string method)
    {
        var response = await _api.SendAsync(_owner, Credential.Jwt, 1, new HttpMethod(method), "/api/v2/events", method == "DELETE" ? null : new { });

        response.Status.ShouldBeOneOf(HttpStatusCode.MethodNotAllowed, HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("/api/events/list", true)]
    [InlineData("/api/v2/events", false)]
    public async Task OnlyTheLegacyRoute_AdvertisesDeprecationAndItsSuccessor(string path, bool legacy)
    {
        var response = await _api.GetAsync(_owner, path);

        response.Header("Deprecation").ShouldBe(legacy ? DeprecationSince20261201 : null);
        response.Header("Link").ShouldBe(legacy ? "</api/v2/events>; rel=\"successor-version\"" : null);
    }

    private static List<long> IdsOf(DeliveryResponse response) => response.Data!["items"]!.AsArray().Select(n => n!["id"]!.GetValue<long>()).ToList();

    private static List<int> ProjectsOf(DeliveryResponse response) => response.Data!["items"]!.AsArray().Select(n => n!["projectId"]?.GetValue<int>()).Where(p => p.HasValue).Select(p => p!.Value).ToList();

    private async Task<long> RecordAsync(int spaceId, int? projectId)
    {
        var record = new EventEntity { Category = EventCategory.DocumentModified, ReferencesJson = "{}", SpaceId = spaceId, ProjectId = projectId, Occurred = DateTimeOffset.UtcNow };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(record).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        });

        return record.Id;
    }
}
