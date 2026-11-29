using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the pilot controller's legacy and canonical routes driven over HTTP through the real API host (Program host builder +
/// Startup: authentication, MVC conventions and filters, the Mediator pipeline with authorization, space scope and validation) on a
/// TestServer over a real, isolated Postgres database and Redis. Users get real built-in roles through teams in space 1. Target tags have no
/// not-found or conflict outcome, so those status classes are covered by the status-decision unit table; this class proves the wiring with
/// the outcomes the domain produces: success, permission denial (403) and validation (400).
/// </summary>
[Trait("Category", "E2E")]
public class TargetTagCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<TargetTagCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const string DeprecationSince20261129 = "@1795910400";
    private const string SuccessorLink = "</api/target-tags>; rel=\"successor-version\"";

    private readonly ApiHostE2EFixture<TargetTagCanonicalRoutesE2ETests> _fixture;

    private string _ownerJwt;
    private string _viewerJwt;

    public TargetTagCanonicalRoutesE2ETests(ApiHostE2EFixture<TargetTagCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _ownerJwt = await CreateUserWithRoleAsync(BuiltInRoles.SpaceOwner);
        _viewerJwt = await CreateUserWithRoleAsync(BuiltInRoles.ProjectViewer);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Create_LegacyAndCanonical_ReturnTheSameEnvelope_WithHttp200()
    {
        var legacyName = UniqueName();
        var canonicalName = UniqueName();

        var legacy = await SendAsync(_ownerJwt, HttpMethod.Post, "/api/target-tags/create", new { name = legacyName });
        var canonical = await SendAsync(_ownerJwt, HttpMethod.Post, "/api/target-tags", new { name = canonicalName });

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.OK);
        WithoutCreatedTag(legacy.Body).ShouldBe(WithoutCreatedTag(canonical.Body));
        legacy.Body["data"]!["targetTag"]!["name"]!.GetValue<string>().ShouldBe(legacyName);
        canonical.Body["data"]!["targetTag"]!["name"]!.GetValue<string>().ShouldBe(canonicalName);
    }

    [Theory]
    [InlineData("/api/target-tags/create", HttpStatusCode.OK)]
    [InlineData("/api/target-tags", HttpStatusCode.InternalServerError)]
    public async Task UnhandledError_LegacyAnswersHttp200_CanonicalAnswersHttp500_WithTheEnvelopeCode500(string path, HttpStatusCode expectedStatus)
    {
        var name = UniqueName();

        await CreateAsync(name);

        var duplicate = await SendAsync(_ownerJwt, HttpMethod.Post, path, new { name });

        duplicate.Status.ShouldBe(expectedStatus, "a duplicate name violates the unique index, an error no exception mapping names");
        duplicate.Body["code"]!.GetValue<int>().ShouldBe(500);
    }

    [Fact]
    public async Task Delete_LegacyAndCanonical_ReturnTheSameEnvelope_WithHttp200()
    {
        var legacy = await SendAsync(_ownerJwt, HttpMethod.Post, "/api/target-tags/delete", new { ids = new[] { 987654 } });
        var canonical = await SendAsync(_ownerJwt, HttpMethod.Delete, "/api/target-tags/987654");

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Raw.ShouldBe(legacy.Raw);
        legacy.Body["data"]!["failIds"]!.AsArray().Select(n => n!.GetValue<int>()).ShouldBe([987654]);
    }

    [Fact]
    public async Task List_LegacyKeepsItsShape_CanonicalPagesTheSameTags()
    {
        await CreateAsync(UniqueName());
        await CreateAsync(UniqueName());

        var legacy = await SendAsync(_ownerJwt, HttpMethod.Get, "/api/target-tags/list");
        var canonical = await SendAsync(_ownerJwt, HttpMethod.Get, $"/api/target-tags?take={Squid.Message.Requests.PagedRequest.MaxTake}");
        var page = await SendAsync(_ownerJwt, HttpMethod.Get, "/api/target-tags?skip=1&take=1");

        legacy.Body["data"]!.AsObject().Select(p => p.Key).ShouldBe(["targetTags"]);
        canonical.Body["data"]!["items"]!.ToJsonString().ShouldBe(legacy.Body["data"]!["targetTags"]!.ToJsonString());
        canonical.Body["data"]!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Body["data"]!["targetTags"]!.AsArray().Count);
        page.Body["data"]!["items"]!.ToJsonString().ShouldBe(new JsonArray(legacy.Body["data"]!["targetTags"]![1]!.DeepClone()).ToJsonString());
    }

    [Theory]
    [InlineData("POST", "/api/target-tags/create", "POST", "/api/target-tags", true)]
    [InlineData("POST", "/api/target-tags/delete", "DELETE", "/api/target-tags/1", false)]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswersHttp403_WithTheSameEnvelope(string legacyMethod, string legacyPath, string canonicalMethod, string canonicalPath, bool isCreate)
    {
        object body = isCreate ? new { name = UniqueName() } : new { ids = new[] { 1 } };

        var legacy = await SendAsync(_viewerJwt, new HttpMethod(legacyMethod), legacyPath, body);
        var canonical = await SendAsync(_viewerJwt, new HttpMethod(canonicalMethod), canonicalPath, isCreate ? body : null);

        legacy.Status.ShouldBe(HttpStatusCode.OK, "a legacy route keeps answering HTTP 200 with the status in the envelope");
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
        legacy.Body["code"]!.GetValue<int>().ShouldBe(403);
        legacy.Body["missingPermission"]!.GetValue<string>().ShouldBe("MachineEdit");
    }

    [Theory]
    [InlineData("take=0")]
    [InlineData("take=501")]
    [InlineData("skip=-1")]
    public async Task InvalidPaging_CanonicalAnswersHttp400_LegacyListIgnoresPaging(string query)
    {
        var canonical = await SendAsync(_ownerJwt, HttpMethod.Get, $"/api/target-tags?{query}");
        var legacy = await SendAsync(_ownerJwt, HttpMethod.Get, $"/api/target-tags/list?{query}");

        canonical.Status.ShouldBe(HttpStatusCode.BadRequest);
        canonical.Body["code"]!.GetValue<int>().ShouldBe(400);
        canonical.Body["fieldErrors"]!.AsArray().ShouldNotBeEmpty();
        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Body["code"]!.GetValue<int>().ShouldBe(200);
    }

    [Theory]
    [InlineData("POST", "/api/target-tags/create", true)]
    [InlineData("POST", "/api/target-tags/delete", true)]
    [InlineData("GET", "/api/target-tags/list", true)]
    [InlineData("POST", "/api/target-tags", false)]
    [InlineData("DELETE", "/api/target-tags/987654", false)]
    [InlineData("GET", "/api/target-tags", false)]
    public async Task OnlyLegacyRoutes_AdvertiseDeprecationAndTheirSuccessor(string method, string path, bool legacy)
    {
        object body = method == "GET" || method == "DELETE" ? null : path.EndsWith("delete") ? new { ids = new[] { 987654 } } : new { name = UniqueName() };

        var response = await SendAsync(_ownerJwt, new HttpMethod(method), path, body);

        response.Status.ShouldBe(HttpStatusCode.OK);
        HeaderOf(response, "Deprecation").ShouldBe(legacy ? DeprecationSince20261129 : null);
        HeaderOf(response, "Link").ShouldBe(legacy ? SuccessorLink : null);
    }

    [Fact]
    public async Task CanonicalDelete_TheRouteIdWins_OverConflictingQueryAndBodyIds()
    {
        var target = await CreateAsync(UniqueName());
        var bystander = await CreateAsync(UniqueName());

        var response = await SendAsync(_ownerJwt, HttpMethod.Delete, $"/api/target-tags/{target}?ids={bystander}", new { ids = new[] { bystander } });
        var remaining = await ListIdsAsync();

        response.Status.ShouldBe(HttpStatusCode.OK);
        response.Body["data"]!["failIds"]!.AsArray().ShouldBeEmpty();
        remaining.ShouldNotContain(target, "the tag named by the URL must be deleted");
        remaining.ShouldContain(bystander, "an id in the query string or body must never redirect a canonical delete");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private sealed record ApiResponse(HttpStatusCode Status, string Raw, JsonNode Body, HttpResponseHeaders Headers);

    private static string UniqueName() => $"canonical-e2e-{Guid.NewGuid():N}";

    private static string HeaderOf(ApiResponse response, string name) => response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    private static string WithoutCreatedTag(JsonNode body)
    {
        var clone = body.DeepClone();

        clone["data"]!["targetTag"]!.AsObject().Remove("id");
        clone["data"]!["targetTag"]!.AsObject().Remove("name");

        return clone.ToJsonString();
    }

    private async Task<int> CreateAsync(string name)
    {
        var response = await SendAsync(_ownerJwt, HttpMethod.Post, "/api/target-tags", new { name });

        return response.Body["data"]!["targetTag"]!["id"]!.GetValue<int>();
    }

    private async Task<List<int>> ListIdsAsync()
    {
        var response = await SendAsync(_ownerJwt, HttpMethod.Get, $"/api/target-tags?take={Squid.Message.Requests.PagedRequest.MaxTake}");

        return response.Body["data"]!["items"]!.AsArray().Select(n => n!["id"]!.GetValue<int>()).ToList();
    }

    private async Task<ApiResponse> SendAsync(string jwt, HttpMethod method, string path, object body = null)
    {
        using var request = new HttpRequestMessage(method, path);

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.Add("X-Space-Id", SpaceId.ToString());

        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new ApiResponse(response.StatusCode, raw, JsonNode.Parse(raw), response.Headers);
    }

    private async Task<string> CreateUserWithRoleAsync(BuiltInRoleDefinition role)
    {
        var userName = $"canonical-e2e-{Guid.NewGuid():N}";
        var user = await _fixture.CreateUserAsync(userName, "123456");

        await _fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>((teams, roles, scopedRoles) => GrantRoleAsync(teams, roles, scopedRoles, user.UserAccount.Id, role));

        return (await _fixture.LoginAsync(userName, "123456")).AccessToken;
    }

    private static async Task GrantRoleAsync(ITeamDataProvider teams, IUserRoleDataProvider roles, IScopedUserRoleDataProvider scopedRoles, int userId, BuiltInRoleDefinition definition)
    {
        var team = new Team { Name = $"canonical-e2e-team-{userId}", SpaceId = SpaceId };

        await teams.AddAsync(team);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });

        var role = await roles.GetByNameAsync(definition.Name) ?? await AddRoleAsync(roles, definition);

        await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = SpaceId });
    }

    private static async Task<UserRole> AddRoleAsync(IUserRoleDataProvider roles, BuiltInRoleDefinition definition)
    {
        var role = new UserRole { Name = definition.Name, IsBuiltIn = true };

        await roles.AddAsync(role);
        await roles.SetPermissionsAsync(role.Id, definition.Permissions.Select(p => p.ToString()).ToList());

        return role;
    }
}
