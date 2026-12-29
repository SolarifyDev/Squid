using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums;
using Squid.Message.Requests;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the canonical routes of the system-level controllers — SpaceController (<c>api/v2/spaces</c>), PermissionController
/// (<c>api/v2/permissions</c>) and SystemController's bootstrap-key rotation (<c>api/v2/bootstrap-keys/rotation</c>) — and the legacy routes
/// they succeed, over HTTP through the real API host (JWT and API-key authentication, MVC conventions and filters, the Mediator pipeline with
/// authorization and validation) on a TestServer over a real, isolated Postgres database, with an administrator holding the built-in System
/// Administrator role and a person holding none. Spaces, permissions and bootstrap keys live outside every space and role scope, so there is no
/// space isolation or scoped list to prove; deleting the default space answers 409 (the legacy route keeps its envelope's 500).
/// </summary>
[Trait("Category", "E2E")]
public class SpaceCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<SpaceCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/spaces";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<SpaceCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _admin;
    private RoutingCaller _person;

    public SpaceCanonicalRoutesE2ETests(ApiHostE2EFixture<SpaceCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, $"admin-{Guid.NewGuid():N}");
        _person = await IdentityTestUsers.CreatePersonAsync(_fixture, $"person-{Guid.NewGuid():N}");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task CreateSpace_Answers201_WithALocationThatReadsTheSpace(Credential credential)
    {
        var canonical = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, Space("created"));
        var id = canonical.Data!["id"]!.GetValue<int>();

        canonical.Status.ShouldBe(HttpStatusCode.Created, canonical.Raw);
        canonical.Header("Location").ShouldBe($"{Base}/{id}");

        var read = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, canonical.Header("Location"));

        read.Status.ShouldBe(HttpStatusCode.OK);
        read.Raw.ShouldBe((await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/spaces/{id}")).Raw);
        ServerTimestamps.AtStoredPrecision(read.Data!).ShouldBe(ServerTimestamps.AtStoredPrecision(canonical.Data!));
    }

    [Theory]
    [InlineData("GET", "")]
    [InlineData("PUT", "")]
    [InlineData("DELETE", "")]
    [InlineData("GET", "/managers")]
    public async Task MissingSpace_CanonicalAnswers404(string method, string suffix)
    {
        var canonical = await _admin.SendAsync(_fixture.Client, Credential.ApiKey, new HttpMethod(method), $"{Base}/{Missing}{suffix}", method == "PUT" ? Space("missing") : null);

        canonical.Status.ShouldBe(HttpStatusCode.NotFound, canonical.Raw);
        canonical.Body!["msg"]!.GetValue<string>().ShouldBe($"Space {Missing} not found");
    }

    [Fact]
    public async Task UpdateAndDelete_TheRouteIdWins_OverBodyAndQueryIds()
    {
        var target = await CreateSpaceAsync("target");
        var bystander = await CreateSpaceAsync("bystander");

        var updated = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"{Base}/{target}", new { id = bystander, name = "renamed", slug = $"renamed-{target}", description = "e2e" });
        var managers = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{target}/managers");
        var legacyManagers = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/spaces/{target}/managers");
        var deleted = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Base}/{target}?id={bystander}");

        updated.Data!["name"]!.GetValue<string>().ShouldBe("renamed");
        managers.Raw.ShouldBe(legacyManagers.Raw);
        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{target}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{bystander}")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AppRunRetention_IsSetOnTheSpaceOfTheRoute_AndNoAnswerOfASpaceChanges()
    {
        var target = await CreateSpaceAsync("retention");
        var bystander = await CreateSpaceAsync("bystander");
        var path = $"{Base}/{target}/app-run-retention-policy";
        var before = (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{target}")).Raw;
        var listedBefore = await InLegacyListAsync(target);

        var unset = await _admin.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, path);
        var set = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, path, new { spaceId = bystander, mode = "Days", quantity = 7 });
        var refused = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, path, new { });
        var notAllowed = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, path, new { mode = "Forever" });

        unset.Data!.ToJsonString().ShouldBe("""{"mode":"Default","quantity":null}""");
        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
        notAllowed.Status.ShouldBe(HttpStatusCode.Forbidden, notAllowed.Raw);
        (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, path)).Data!.ToJsonString().ShouldBe("""{"mode":"Days","quantity":7}""");
        (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{bystander}/app-run-retention-policy")).Data!["mode"]!.GetValue<string>().ShouldBe("Default");
        (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{Missing}/app-run-retention-policy")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{target}")).Raw.ShouldBe(before);
        (await InLegacyListAsync(target)).ShouldBe(listedBefore);
        System.Text.Json.Nodes.JsonNode.Parse(listedBefore)!.AsObject().Select(f => f.Key).ShouldBe(["id", "name", "slug", "description", "isDefault", "taskQueueStopped", "isPrivate"], "what 1.9.17 lists about a space without a runbook retention");
    }

    [Fact]
    public async Task DefaultSpace_RefusesDeletion_CanonicalAnswers409_WhereLegacyAnswers200WithCode500()
    {
        var canonical = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Base}/1");
        var legacy = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/spaces/delete", new { id = 1 });

        canonical.Status.ShouldBe(HttpStatusCode.Conflict);
        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(500);
        legacy.Body!["msg"]!.GetValue<string>().ShouldBe("Cannot delete the default space");
        canonical.Body!["msg"]!.GetValue<string>().ShouldBe("Cannot delete the default space");
    }

    [Theory]
    [InlineData(Credential.Jwt, "/api/spaces/list", Base)]
    [InlineData(Credential.ApiKey, "/api/spaces/list", Base)]
    [InlineData(Credential.Jwt, "/api/permissions/all", "/api/v2/permissions")]
    [InlineData(Credential.ApiKey, "/api/permissions/all", "/api/v2/permissions")]
    public async Task Lists_PageTheLegacyList(Credential credential, string legacyPath, string canonicalPath)
    {
        await CreateSpaceAsync("listed");

        var legacy = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, legacyPath);
        var canonical = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{canonicalPath}?take={PagedRequest.MaxTake}");
        var page = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{canonicalPath}?skip=1&take=1");

        var legacyItems = InIdOrder(legacy.Data!.AsArray());

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data!["items"]!.AsArray().Select(i => i!.ToJsonString()).ShouldBe(legacyItems);
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacyItems.Count);
        page.Data!["items"]!.AsArray().Select(i => i!.ToJsonString()).ShouldBe([legacyItems[1]]);
    }

    [Fact]
    public async Task PermissionCatalog_IsReadableByEverySignedInCaller()
    {
        var canonical = await _person.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, "/api/v2/permissions", spaceId: null);

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(Enum.GetValues<Permission>().Length);
        canonical.Data!["items"]!.AsArray().Count.ShouldBe(Math.Min(PagedRequest.DefaultTake, Enum.GetValues<Permission>().Length));
    }

    [Theory]
    [InlineData("""{"surface":"Tentacle"}""", HttpStatusCode.OK)]
    [InlineData("""{"surface":"NoSuchSurface"}""", HttpStatusCode.InternalServerError)]
    public async Task BootstrapKeyRotation_CanonicalAnswersWhatLegacyAnswers(string body, HttpStatusCode canonicalStatus)
    {
        var legacy = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/system/bootstrap-keys/rotate", body);
        var canonical = await _admin.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, "/api/v2/bootstrap-keys/rotation", body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(canonicalStatus, canonical.Raw);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("GET", "/api/spaces/list", "GET", Base)]
    [InlineData("POST", "/api/spaces/create", "POST", Base)]
    [InlineData("POST", "/system/bootstrap-keys/rotate", "POST", "/api/v2/bootstrap-keys/rotation")]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswersHttp403_WithTheSameEnvelope(string legacyMethod, string legacyPath, string canonicalMethod, string canonicalPath)
    {
        var body = legacyMethod == "POST" ? new { name = "denied", slug = "denied", surface = "Tentacle" } : null;

        var legacy = await _person.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(legacyMethod), legacyPath, body, spaceId: null);
        var canonical = await _person.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(canonicalMethod), canonicalPath, body, spaceId: null);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("GET", "/api/spaces/list", "</api/v2/spaces>")]
    [InlineData("GET", "/api/spaces/1", "</api/v2/spaces/1>")]
    [InlineData("GET", "/api/spaces/1/managers", "</api/v2/spaces/1/managers>")]
    [InlineData("GET", "/api/permissions/all", "</api/v2/permissions>")]
    [InlineData("POST", "/system/bootstrap-keys/rotate", "</api/v2/bootstrap-keys/rotation>")]
    public async Task LegacyRoutes_AdvertiseTheirCanonicalSuccessor(string method, string path, string link)
    {
        var answer = await _admin.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method == "POST" ? new { surface = "NoSuchSurface" } : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe("@1796169600");
        answer.Header("Link").ShouldBe($"{link}; rel=\"successor-version\"");
    }

    // The legacy lists carry no ORDER BY; the catalog (no ids) keeps its order, rows are compared in id order.
    private static List<string> InIdOrder(System.Text.Json.Nodes.JsonArray items) => items.OrderBy(i => i!["id"]?.GetValue<int>() ?? 0).Select(i => i!.ToJsonString()).ToList();

    private async Task<string> InLegacyListAsync(int id) => (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/spaces/list")).Data!.AsArray().Single(i => i!["id"]!.GetValue<int>() == id)!.ToJsonString();

    private static object Space(string name)
    {
        var unique = Guid.NewGuid().ToString("N")[..8];

        return new { name = $"{name}-{unique}", slug = $"s-{unique}", description = "e2e" };
    }

    private async Task<int> CreateSpaceAsync(string name) => (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, Space(name))).Data!["id"]!.GetValue<int>();
}
