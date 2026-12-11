using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Channels;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: ChannelController's canonical and legacy routes over HTTP through the real API host (JWT and API-key authentication, MVC
/// conventions and filters, the Mediator pipeline with space membership, authorization, role scopes and validation) on a TestServer over a
/// real, isolated Postgres database, with callers holding real built-in roles through teams. The canonical update replaces the channel its
/// route names, while the legacy update (pinned elsewhere) keeps adding the posted channel. No channel outcome is a conflict, so 409 is
/// covered by the rules' unit decision table.
/// </summary>
[Trait("Category", "E2E")]
public class ChannelCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<ChannelCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/channels";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<ChannelCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _owner;
    private RoutingCaller _viewer;
    private PinnedProject _project;

    public ChannelCanonicalRoutesE2ETests(ApiHostE2EFixture<ChannelCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _viewer = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        _project = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"channels-{Guid.NewGuid():N}");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Create_Answers201_WithALocationThatReadsTheChannel(Credential credential)
    {
        var created = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, Channel("created"));
        var id = created.Data!["id"]!.GetValue<int>();

        created.Status.ShouldBe(HttpStatusCode.Created, created.Raw);
        created.Code.ShouldBe(201);
        created.Header("Location").ShouldBe($"{Base}/{id}");

        var read = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, created.Header("Location"));

        read.Status.ShouldBe(HttpStatusCode.OK);
        ServerTimestamps.AtStoredPrecision(read.Data!).ShouldBe(ServerTimestamps.AtStoredPrecision(created.Data!));
    }

    [Theory]
    [InlineData(Credential.Jwt, "GET")]
    [InlineData(Credential.ApiKey, "GET")]
    [InlineData(Credential.Jwt, "PUT")]
    [InlineData(Credential.ApiKey, "PUT")]
    [InlineData(Credential.Jwt, "DELETE")]
    [InlineData(Credential.ApiKey, "DELETE")]
    public async Task MissingChannel_IsNotFound(Credential credential, string method)
    {
        var answer = await _owner.SendAsync(_fixture.Client, credential, new HttpMethod(method), $"{Base}/{Missing}", method == "PUT" ? Channel("missing") : null);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldBe(404);
    }

    [Fact]
    public async Task ChannelOfAnotherSpace_IsNotFound()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var foreign = await CreateInSpaceAsync(spaceB);

        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{foreign}");

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task UpdateAndDelete_TheRouteIdWins_AndTheUpdateReplacesInPlace(Credential credential)
    {
        var target = await CreateAsync("target");
        var bystander = await CreateAsync("bystander");
        var before = await CountAsync();

        var updated = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{target}", new { id = bystander, channel = ChannelModel("renamed") });

        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        updated.Data!["id"]!.GetValue<int>().ShouldBe(target);
        (await ChannelAsync(target))!.Name.ShouldStartWith("renamed-");
        (await CountAsync()).ShouldBe(before, "the canonical update replaces the channel its route names; it never adds one");

        var deleted = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Delete, $"{Base}/{target}?ids={bystander}");

        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        (await ChannelAsync(target)).ShouldBeNull();
        (await ChannelAsync(bystander))!.Name.ShouldStartWith("bystander-");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesTheSameChannelsTheLegacyListShows(Credential credential)
    {
        await CreateAsync("listed");

        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/channels/list?projectId={_project.ProjectId}&pageIndex=1&pageSize=500");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?projectId={_project.ProjectId}&take=500");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data!["items"]!.ToJsonString().ShouldBe(legacy.Data!["channels"]!.ToJsonString());
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!["count"]!.GetValue<int>());
    }

    [Fact]
    public async Task List_WithAnInvalidPage_IsABadRequest()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?take=0");

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Raw);
        answer.Code.ShouldBe(400);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswers403_WithTheSameEnvelope(Credential credential)
    {
        var body = Channel("denied");

        var legacy = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/channels/create", body);
        var canonical = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("POST", "/api/channels/create")]
    [InlineData("POST", "/api/channels/update")]
    [InlineData("POST", "/api/channels/delete")]
    [InlineData("GET", "/api/channels/list")]
    public async Task EveryLegacyRoute_AdvertisesDeprecationAndItsSuccessor(string method, string path)
    {
        var answer = await _viewer.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method == "POST" ? "{}" : null);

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

    [Fact]
    public async Task CanonicalList_ShowsAProjectScopedCallerOnlyTheChannelsOfItsProjects()
    {
        var other = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"other-{Guid.NewGuid():N}");
        var scoped = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [_project.ProjectId], 1);

        var answer = await scoped.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?take=500");
        var projects = answer.Data!["items"]!.AsArray().Select(c => c!["projectId"]!.GetValue<int>()).Distinct().ToList();

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        projects.ShouldBe([_project.ProjectId]);
        projects.ShouldNotContain(other.ProjectId);
    }

    private object Channel(string name) => new { channel = ChannelModel(name) };

    private object ChannelModel(string name) => new { name = $"{name}-{Guid.NewGuid():N}", slug = $"{name}-{Guid.NewGuid():N}", projectId = _project.ProjectId, lifecycleId = _project.LifecycleId, spaceId = 1 };

    private async Task<int> CreateAsync(string name) => (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, Channel(name))).Data!["id"]!.GetValue<int>();

    private async Task<int> CreateInSpaceAsync(int spaceId)
    {
        var channel = new Channel { Name = $"iso-{Guid.NewGuid():N}", Slug = $"iso-{Guid.NewGuid():N}", ProjectId = _project.ProjectId, SpaceId = spaceId };

        await _fixture.Run<IChannelDataProvider>(provider => provider.AddChannelAsync(channel));

        return channel.Id;
    }

    private Task<Channel> ChannelAsync(int id) => _fixture.Run<IChannelDataProvider, Channel>(provider => provider.GetChannelByIdInSpaceAsync(id, 1));

    private Task<int> CountAsync() => _fixture.Run<IChannelDataProvider, int>(async provider => (await provider.GetChannelPagingAsync(spaceId: 1).ConfigureAwait(false)).count);
}
