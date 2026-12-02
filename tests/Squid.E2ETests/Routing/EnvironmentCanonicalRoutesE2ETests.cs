using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Environments;
using Squid.E2ETests.Infrastructure;
using Xunit;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: EnvironmentController's canonical and legacy routes over HTTP through the real API host (JWT and API-key authentication,
/// MVC conventions and filters, the Mediator pipeline with space membership, authorization, role scopes and validation) on a TestServer over
/// a real, isolated Postgres database, with callers holding real built-in roles through teams. The create answers its resource wrapped
/// (<c>{ environment: {...} }</c>), so the Location is read from the one object the data wraps. No environment outcome is a conflict, so 409
/// is covered by the rules' unit decision table.
/// </summary>
[Trait("Category", "E2E")]
public class EnvironmentCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<EnvironmentCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/environments";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<EnvironmentCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _owner;
    private RoutingCaller _viewer;

    public EnvironmentCanonicalRoutesE2ETests(ApiHostE2EFixture<EnvironmentCanonicalRoutesE2ETests> fixture)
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
    public async Task Create_Answers201_WithALocationReadFromTheWrappedEnvironment(Credential credential)
    {
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, Environment("created"));
        var id = canonical.Data!["environment"]!["id"]!.GetValue<int>();

        canonical.Status.ShouldBe(HttpStatusCode.Created, canonical.Raw);
        canonical.Header("Location").ShouldBe($"{Base}/{id}");

        var read = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, canonical.Header("Location"));

        read.Status.ShouldBe(HttpStatusCode.OK);
        ServerTimestamps.AtStoredPrecision(read.Data!).ShouldBe(ServerTimestamps.AtStoredPrecision(canonical.Data!["environment"]!));
    }

    [Theory]
    [InlineData(Credential.Jwt, "GET")]
    [InlineData(Credential.ApiKey, "GET")]
    [InlineData(Credential.Jwt, "PUT")]
    [InlineData(Credential.ApiKey, "PUT")]
    [InlineData(Credential.Jwt, "DELETE")]
    [InlineData(Credential.ApiKey, "DELETE")]
    public async Task MissingEnvironment_IsNotFound(Credential credential, string method)
    {
        var answer = await _owner.SendAsync(_fixture.Client, credential, new HttpMethod(method), $"{Base}/{Missing}", method == "PUT" ? Environment("missing") : null);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldBe(404);
    }

    [Fact]
    public async Task MissingEnvironment_OnTheLegacyUpdate_StillAnswersHttp200WithCode500()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/environments/update", new { id = Missing, spaceId = 1, name = "missing" });

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Code.ShouldBe(500);
        answer.Body!["msg"]!.GetValue<string>().ShouldBe("Environment not found");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task UpdateAndDelete_TheRouteIdWins_OverBodyAndQueryIds(Credential credential)
    {
        var target = await CreateAsync("target");
        var bystander = await CreateAsync("bystander");

        var updated = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{target}", new { id = bystander, spaceId = 1, name = $"renamed-{Guid.NewGuid():N}", slug = $"renamed-{Guid.NewGuid():N}" });
        var deleted = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Delete, $"{Base}/{target}?ids={bystander}");

        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        updated.Data!["environment"]!["id"]!.GetValue<int>().ShouldBe(target);
        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        (await EnvironmentAsync(target)).ShouldBeNull();
        (await EnvironmentAsync(bystander))!.Name.ShouldStartWith("bystander-");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesTheSameEnvironmentsTheLegacyListShows(Credential credential)
    {
        await CreateAsync("listed");

        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/environments/list?pageIndex=1&pageSize=500");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take=500");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data!["items"]!.AsArray().Select(n => n!.ToJsonString()).ShouldBe(legacy.Data!["environments"]!.AsArray().Select(n => n!.ToJsonString()), ignoreOrder: true);
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!["count"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswers403_WithTheSameEnvelope(Credential credential)
    {
        var body = Environment("denied");

        var legacy = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/environments/create", body);
        var canonical = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("POST", "/api/environments/create")]
    [InlineData("POST", "/api/environments/update")]
    [InlineData("POST", "/api/environments/delete")]
    [InlineData("GET", "/api/environments/list")]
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

    private static object Environment(string name) => new { spaceId = 1, name = $"{name}-{Guid.NewGuid():N}", slug = $"{name}-{Guid.NewGuid():N}", sortOrder = 1 };

    private async Task<int> CreateAsync(string name) => (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, Environment(name))).Data!["environment"]!["id"]!.GetValue<int>();

    private async Task<int> CreateInSpaceAsync(int spaceId)
    {
        var environment = new DeploymentEnvironment { Name = $"iso-{Guid.NewGuid():N}", Slug = $"iso-{Guid.NewGuid():N}", SpaceId = spaceId };

        await _fixture.Run<IEnvironmentDataProvider>(provider => provider.AddEnvironmentAsync(environment));

        return environment.Id;
    }

    private Task<DeploymentEnvironment> EnvironmentAsync(int id) => _fixture.Run<IEnvironmentDataProvider, DeploymentEnvironment>(provider => provider.GetEnvironmentByIdAsync(id));
}
