using System.Net;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>
/// High fidelity: ExternalFeedController's canonical and legacy routes over HTTP through the real API host (JWT and API-key authentication, MVC
/// conventions and filters, the Mediator pipeline with space membership, authorization and validation) on a TestServer over a real, isolated
/// Postgres database, with callers holding real built-in roles through teams. The upstream feed is a real HTTP server on a loopback port that
/// records every request, so the canonical twins of the routes that call upstream are shown to send exactly the requests the legacy routes send.
/// </summary>
[Trait("Category", "E2E")]
public class ExternalFeedCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<ExternalFeedCanonicalRoutesE2ETests>>, IAsyncLifetime, IDisposable
{
    private const string Base = "/api/v2/external-feeds";
    private const int BuiltInFeedId = 1;
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<ExternalFeedCanonicalRoutesE2ETests> _fixture;
    private readonly RecordingFeedServer _upstream = new();

    private RoutingCaller _owner;
    private RoutingCaller _viewer;

    public ExternalFeedCanonicalRoutesE2ETests(ApiHostE2EFixture<ExternalFeedCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _viewer = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _upstream.Dispose();

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Create_Answers201_WithALocationThatReadsTheFeed_AndNeverThePassword(Credential credential)
    {
        var created = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, Feed("created", password: "s3cret"));
        var id = created.Data!["externalFeed"]!["id"]!.GetValue<int>();

        created.Status.ShouldBe(HttpStatusCode.Created, created.Raw);
        created.Header("Location").ShouldBe($"{Base}/{id}");
        created.Raw.ShouldNotContain("s3cret");

        var read = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, created.Header("Location"));

        read.Status.ShouldBe(HttpStatusCode.OK);
        ServerTimestamps.AtStoredPrecision(read.Data!).ShouldBe(ServerTimestamps.AtStoredPrecision(created.Data!["externalFeed"]!));
        read.Data!["passwordHasValue"]!.GetValue<bool>().ShouldBeTrue();
        read.Raw.ShouldNotContain("s3cret");
    }

    [Theory]
    [InlineData(Credential.Jwt, "GET")]
    [InlineData(Credential.ApiKey, "GET")]
    [InlineData(Credential.Jwt, "PUT")]
    [InlineData(Credential.ApiKey, "PUT")]
    [InlineData(Credential.Jwt, "DELETE")]
    [InlineData(Credential.ApiKey, "DELETE")]
    public async Task MissingFeed_IsNotFound(Credential credential, string method)
    {
        var answer = await _owner.SendAsync(_fixture.Client, credential, new HttpMethod(method), $"{Base}/{Missing}", method == "PUT" ? Feed("missing") : null);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldBe(404);
    }

    [Fact]
    public async Task FeedOfAnotherSpace_IsNotFound()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var foreign = await CreateInSpaceAsync(spaceB);

        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{foreign}");

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task UpdateAndDelete_TheRouteIdWins_AndABlankPasswordKeepsTheStoredOne(Credential credential)
    {
        var target = await CreateAsync("target", password: "kept");
        var bystander = await CreateAsync("bystander");

        var updated = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{target}", new { id = bystander, spaceId = 1, feedType = "Helm", feedUri = _upstream.BaseUri, username = "reader", passwordNewValue = "", name = $"renamed-{Guid.NewGuid():N}", slug = $"renamed-{Guid.NewGuid():N}" });

        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        updated.Data!["externalFeed"]!["id"]!.GetValue<int>().ShouldBe(target);
        updated.Data!["externalFeed"]!["passwordHasValue"]!.GetValue<bool>().ShouldBeTrue();
        (await PasswordAsync(target)).ShouldNotBeNullOrEmpty("a blank passwordNewValue keeps the stored password");

        var deleted = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Delete, $"{Base}/{target}?ids={bystander}");

        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        (await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{target}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{bystander}")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DeletingTheBuiltInFeed_IsAConflict()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Base}/{BuiltInFeedId}");

        answer.Status.ShouldBe(HttpStatusCode.Conflict, answer.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesTheSameFeedsTheLegacyListShows(Credential credential)
    {
        await CreateAsync("listed");

        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/external-feeds/list?pageIndex=1&pageSize=500");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take=500");
        var firstPage = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take=1&skip=1");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data!["items"]!.AsArray().Select(n => n!.ToJsonString()).ShouldBe(legacy.Data!["externalFeeds"]!.AsArray().Select(n => n!.ToJsonString()), ignoreOrder: true);
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!["count"]!.GetValue<int>());
        firstPage.Data!["items"]!.AsArray().Single()!.ToJsonString().ShouldBe(canonical.Data!["items"]!.AsArray()[1]!.ToJsonString());
    }

    [Fact]
    public async Task List_WithoutASpace_IsRefused_NeverWidenedToEverySpace()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Base, spaceId: null);

        answer.Status.ShouldBe(HttpStatusCode.Forbidden, answer.Raw);
    }

    [Fact]
    public async Task CanonicalList_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var caller = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1, spaceB);

        (await SpaceIsolation.ViolationsAsync(_fixture.Client, caller.Jwt, new SpaceScopedList(Base, CreateInSpaceAsync), (1, spaceB))).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswers403_WithTheSameEnvelope(Credential credential)
    {
        var body = Feed("denied");

        var legacy = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/external-feeds/create", body);
        var canonical = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Fact]
    public async Task UpstreamCalls_TheCanonicalTwinsSendExactlyTheRequestsTheLegacyRoutesSend()
    {
        var helm = await CreateAsync("helm", password: "upstream-secret");
        var nuget = await CreateAsync("nuget", feedType: "NuGet");

        foreach (var (legacy, canonical) in UpstreamCallPairs(helm, nuget))
        {
            var legacyAnswer = await SendAsync(legacy);
            var legacyRequests = _upstream.TakeRequests();
            var canonicalAnswer = await SendAsync(canonical);
            var canonicalRequests = _upstream.TakeRequests();

            legacyRequests.ShouldNotBeEmpty($"{legacy.Path} should reach the upstream feed");
            canonicalRequests.ShouldBe(legacyRequests, $"{canonical.Method} {canonical.Path} must send what {legacy.Method} {legacy.Path} sends");
            canonicalAnswer.Raw.ShouldBe(legacyAnswer.Raw, $"{canonical.Path} answers what {legacy.Path} answers");
        }
    }

    [Fact]
    public async Task UpstreamCalls_CarryTheStoredCredentials()
    {
        var helm = await CreateAsync("credentials", password: "upstream-secret");

        await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{helm}/packages?query=acme");

        _upstream.TakeRequests().ShouldAllBe(r => r.EndsWith($"auth=Basic {Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("reader:upstream-secret"))}"));
    }

    // A real failure of the network: a port nobody listens on. The other kinds are in the unit tests: whether a made-up name resolves depends on the computer's proxy.
    [Fact]
    public async Task AFeedThatCannotBeReached_IsToldWithItsHostAndTheReason()
    {
        var address = $"127.0.0.1:{FreePort()}";
        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = 1, feedType = "Helm", feedUri = $"http://{address}/charts", name = "Down", slug = $"down-{Guid.NewGuid():N}" });
        var feed = created.Data!["externalFeed"]!["id"]!.GetValue<int>();

        foreach (var path in new[] { $"{Base}/{feed}/packages?query=web", $"{Base}/{feed}/packages/web/versions", $"/api/external-feeds/package-versions?feedId={feed}&packageId=web" })
        {
            var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, path);

            answer.Body!["code"]!.GetValue<int>().ShouldBe(500, answer.Raw);
            var expected = $"The feed \"Down\" could not be read: {address} refused the connection.";

            if (path.StartsWith(Base)) answer.Body["msg"]!.GetValue<string>().ShouldBe(expected);
            else answer.Body["msg"]!.GetValue<string>().ShouldStartWith($"{expected} → ", customMessage: "an older route goes on saying what the library said too");
        }
    }

    [Theory]
    [InlineData("POST", "/api/external-feeds/create", "/api/v2/external-feeds")]
    [InlineData("POST", "/api/external-feeds/update", "/api/v2/external-feeds")]
    [InlineData("POST", "/api/external-feeds/delete", "/api/v2/external-feeds")]
    [InlineData("GET", "/api/external-feeds/list", "/api/v2/external-feeds")]
    [InlineData("POST", "/api/external-feeds/test", "/api/v2/external-feeds")]
    [InlineData("GET", "/api/external-feeds/search-packages", "/api/v2/external-feeds")]
    [InlineData("GET", "/api/external-feeds/package-versions", "/api/v2/external-feeds")]
    [InlineData("POST", "/api/external-feeds/package-notes", "/api/v2/external-feeds/package-notes")]
    public async Task EveryLegacyRoute_AdvertisesDeprecationAndItsSuccessor(string method, string path, string successor)
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method == "POST" ? "{}" : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe("@1796169600");
        answer.Header("Link").ShouldBe($"<{successor}>; rel=\"successor-version\"");
    }

    private IEnumerable<(Call Legacy, Call Canonical)> UpstreamCallPairs(int helm, int nuget)
    {
        yield return (new Call("POST", "/api/external-feeds/test", new { id = helm }), new Call("POST", $"{Base}/{helm}/connection-tests", null));
        yield return (new Call("GET", $"/api/external-feeds/search-packages?feedId={helm}&query=acme&take=5", null), new Call("GET", $"{Base}/{helm}/packages?query=acme&take=5", null));
        yield return (new Call("GET", $"/api/external-feeds/search-packages?feedId={nuget}&query=acme%20web&take=7", null), new Call("GET", $"{Base}/{nuget}/packages?query=acme%20web&take=7", null));
        yield return (new Call("GET", $"/api/external-feeds/package-versions?feedId={helm}&packageId={RecordingFeedServer.Chart}&take=1&includePreRelease=true", null), new Call("GET", $"{Base}/{helm}/packages/{RecordingFeedServer.Chart}/versions?take=1&includePreRelease=true", null));
        yield return (new Call("GET", $"/api/external-feeds/package-versions?feedId={nuget}&packageId=Acme.Web&filter=1.2", null), new Call("GET", $"{Base}/{nuget}/packages/Acme.Web/versions?filter=1.2", null));
        yield return (new Call("POST", "/api/external-feeds/package-notes", new { packages = new[] { new { feedId = helm, packageId = RecordingFeedServer.Chart, version = "1.2.0" } } }), new Call("GET", $"{Base}/package-notes?packages[0].feedId={helm}&packages[0].packageId={RecordingFeedServer.Chart}&packages[0].version=1.2.0", null));
    }

    private Task<RoutingAnswer> SendAsync(Call call) => _owner.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(call.Method), call.Path, call.Body);

    private object Feed(string name, string feedType = "Helm", string password = null) => new { spaceId = 1, feedType, feedUri = _upstream.BaseUri + name, username = "reader", password, name = $"{name}-{Guid.NewGuid():N}", slug = $"{name}-{Guid.NewGuid():N}" };

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<int> CreateAsync(string name, string feedType = "Helm", string password = null) => (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, Feed(name, feedType, password))).Data!["externalFeed"]!["id"]!.GetValue<int>();

    private async Task<int> CreateInSpaceAsync(int spaceId)
    {
        var feed = new ExternalFeed { FeedType = "Helm", FeedUri = _upstream.BaseUri, Name = $"iso-{Guid.NewGuid():N}", Slug = $"iso-{Guid.NewGuid():N}", SpaceId = spaceId, Properties = "{}", PackageAcquisitionLocationOptions = "[]" };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(feed);
            await unitOfWork.SaveChangesAsync();
        });

        return feed.Id;
    }

    private Task<string> PasswordAsync(int id) => _fixture.Run<IRepository, string>(repository => repository.QueryNoTracking<ExternalFeed>(f => f.Id == id).Select(f => f.Password).SingleAsync(CancellationToken.None));

    private sealed record Call(string Method, string Path, object Body);
}
