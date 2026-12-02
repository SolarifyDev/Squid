using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Requests;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: TeamController's canonical routes — the team, its members and its role assignments as sub-resources — and the legacy routes
/// they succeed, over HTTP through the real API host (JWT and API-key authentication, MVC conventions and filters, the Mediator pipeline with
/// space membership, authorization and validation) on a TestServer over a real, isolated Postgres database, with an administrator holding the
/// built-in System Administrator role and a person holding no role. The team list is the one narrowed by space: as on the legacy list, the
/// space is named in the query string and TeamView is checked at system level. Teams, members and role assignments are not role-scope
/// resources, so no scoped list applies; built-in teams refuse changes with 409. Role assignments are managed with their team even when they grant in another space.
/// </summary>
[Trait("Category", "E2E")]
public class TeamCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<TeamCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/teams";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<TeamCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _admin;
    private RoutingCaller _person;
    private int _personId;

    public TeamCanonicalRoutesE2ETests(ApiHostE2EFixture<TeamCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        var personName = $"person-{Guid.NewGuid():N}";

        _admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, $"admin-{Guid.NewGuid():N}");
        _person = await IdentityTestUsers.CreatePersonAsync(_fixture, personName);
        _personId = await IdentityTestUsers.UserIdAsync(_fixture, personName);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Create_Answers201_WithALocationThatReadsTheTeam(Credential credential)
    {
        var canonical = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, Team("created"));
        var legacy = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/teams/create", Team("created-legacy"));
        var id = canonical.Data!["id"]!.GetValue<int>();

        canonical.Status.ShouldBe(HttpStatusCode.Created, canonical.Raw);
        canonical.Header("Location").ShouldBe($"{Base}/{id}");
        legacy.Data!.AsObject().Select(p => p.Key).ShouldBe(canonical.Data!.AsObject().Select(p => p.Key));

        var read = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, canonical.Header("Location"));

        read.Status.ShouldBe(HttpStatusCode.OK);
        read.Raw.ShouldBe((await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/teams/{id}")).Raw);
        ServerTimestamps.AtStoredPrecision(read.Data!).ShouldBe(ServerTimestamps.AtStoredPrecision(canonical.Data!));
    }

    [Theory]
    [InlineData("GET", "")]
    [InlineData("PUT", "")]
    [InlineData("DELETE", "")]
    [InlineData("GET", "/members")]
    [InlineData("POST", "/members")]
    [InlineData("DELETE", "/members/1")]
    [InlineData("GET", "/role-assignments")]
    public async Task MissingTeam_CanonicalAnswers404(string method, string suffix)
    {
        var body = method is "PUT" or "POST" ? new { name = "missing", userId = _personId } : null;

        var canonical = await _admin.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), $"{Base}/{Missing}{suffix}", body);

        canonical.Status.ShouldBe(HttpStatusCode.NotFound, canonical.Raw);
        canonical.Body!["msg"]!.GetValue<string>().ShouldBe($"Team {Missing} not found");
    }

    [Fact]
    public async Task Update_AndDelete_TheRouteIdWins_OverBodyAndQueryIds()
    {
        var target = await CreateTeamAsync("target");
        var bystander = await CreateTeamAsync("bystander");

        var updated = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"{Base}/{target}", new { id = bystander, name = "renamed" });
        var deleted = await _admin.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Delete, $"{Base}/{target}?id={bystander}");

        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        updated.Data!["name"]!.GetValue<string>().ShouldBe("renamed");
        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{target}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{bystander}")).Data!["name"]!.GetValue<string>().ShouldStartWith("bystander");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Members_AreASubResource_AddedListedAndRemovedOnTheTeamTheRouteNames(Credential credential)
    {
        var team = await CreateTeamAsync("members");
        var bystander = await CreateTeamAsync("members-bystander");

        var added = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Post, $"{Base}/{team}/members", new { teamId = bystander, userId = _personId });
        var listed = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{team}/members");
        var legacy = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/teams/{team}/members");

        added.Status.ShouldBe(HttpStatusCode.OK, added.Raw);
        listed.Data!["items"]!.ToJsonString().ShouldBe(legacy.Data!.ToJsonString());
        listed.Data!["totalCount"]!.GetValue<int>().ShouldBe(1);
        (await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{bystander}/members")).Data!["totalCount"]!.GetValue<int>().ShouldBe(0);

        var removed = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Delete, $"{Base}/{team}/members/{_personId}?userId=1");

        removed.Status.ShouldBe(HttpStatusCode.OK, removed.Raw);
        (await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{team}/members")).Data!["totalCount"]!.GetValue<int>().ShouldBe(0);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task RoleAssignments_AreASubResource_AssignedScopedListedAndRemoved_OnTheTeamTheRouteNames(Credential credential)
    {
        var team = await CreateTeamAsync("assignments");
        var roleId = await RoleIdAsync(BuiltInRoles.ProjectViewer.Name);

        var assigned = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Post, $"{Base}/{team}/role-assignments", new { userRoleId = roleId });
        var assignmentId = assigned.Data!["id"]!.GetValue<int>();
        var scoped = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{team}/role-assignments/{assignmentId}/scope", new { scopedUserRoleId = Missing, projectIds = new[] { 7 }, environmentIds = Array.Empty<int>(), projectGroupIds = Array.Empty<int>() });
        var listed = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{team}/role-assignments");
        var legacy = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/teams/{team}/roles");

        assigned.Status.ShouldBe(HttpStatusCode.OK, assigned.Raw);
        scoped.Status.ShouldBe(HttpStatusCode.OK, scoped.Raw);
        scoped.Data!["projectIds"]!.AsArray().Select(n => n!.GetValue<int>()).ShouldBe([7]);
        listed.Data!["items"]!.ToJsonString().ShouldBe(legacy.Data!.ToJsonString());

        var removed = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Delete, $"{Base}/{team}/role-assignments/{assignmentId}?scopedUserRoleId={Missing}");

        removed.Status.ShouldBe(HttpStatusCode.OK, removed.Raw);
        (await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{team}/role-assignments")).Data!["totalCount"]!.GetValue<int>().ShouldBe(0);
    }

    [Theory]
    [InlineData(Credential.Jwt, "DELETE")]
    [InlineData(Credential.ApiKey, "DELETE")]
    [InlineData(Credential.Jwt, "PUT")]
    [InlineData(Credential.ApiKey, "PUT")]
    public async Task AnotherTeamsAssignment_CanonicalAnswers404_AndTheAssignmentIsUntouched(Credential credential, string method)
    {
        var owner = await CreateTeamAsync("owner");
        var other = await CreateTeamAsync("other");
        var assignmentId = (await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Post, $"{Base}/{owner}/role-assignments", new { userRoleId = await RoleIdAsync(BuiltInRoles.ProjectViewer.Name) })).Data!["id"]!.GetValue<int>();
        var before = (await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{owner}/role-assignments")).Raw;
        var path = $"{Base}/{other}/role-assignments/{assignmentId}" + (method == "PUT" ? "/scope" : string.Empty);

        var answer = await _admin.SendAsync(_fixture.Client, credential, new HttpMethod(method), path, method == "PUT" ? new { projectIds = new[] { 7 } } : null);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Body!["msg"]!.GetValue<string>().ShouldBe($"Scoped user role {assignmentId} not found");
        (await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{owner}/role-assignments")).Raw.ShouldBe(before, "a URL naming one team must never change another team's assignment");
    }

    [Theory]
    [InlineData("PUT", "/api/v2/teams/2", "Cannot modify a built-in team")]
    [InlineData("DELETE", "/api/v2/teams/2", "Cannot delete a built-in team")]
    [InlineData("POST", "/api/v2/teams/2/members", "Cannot manually add members to the Everyone team")]
    [InlineData("DELETE", "/api/v2/teams/2/members/1", "Cannot manually remove members from the Everyone team")]
    public async Task BuiltInTeams_RefuseChanges_CanonicalAnswers409(string method, string path, string message)
    {
        var everyone = (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/v2/teams/2")).Data!["name"]!.GetValue<string>();
        var answer = await _admin.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method is "PUT" or "POST" ? new { name = "renamed", userId = _personId } : null);

        everyone.ShouldBe("Everyone");
        answer.Status.ShouldBe(HttpStatusCode.Conflict, answer.Raw);
        answer.Body!["msg"]!.GetValue<string>().ShouldBe(message);
    }

    [Fact]
    public async Task ScopeOfAMissingAssignment_CanonicalAnswers404()
    {
        var team = await CreateTeamAsync("scope-missing");

        var canonical = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"{Base}/{team}/role-assignments/{Missing}/scope", new { projectIds = Array.Empty<int>() });

        canonical.Status.ShouldBe(HttpStatusCode.NotFound, canonical.Raw);
        canonical.Body!["msg"]!.GetValue<string>().ShouldBe($"Scoped user role {Missing} not found");
    }

    [Fact]
    public async Task List_ShowsTheNamedSpacesTeamsAndTheSystemTeams_NeverAnotherSpaces()
    {
        var spaces = (A: await SpaceIsolation.CreateSpaceAsync(_fixture), B: await SpaceIsolation.CreateSpaceAsync(_fixture));
        var inA = await CreateTeamAsync("iso-a", spaces.A);
        var inB = await CreateTeamAsync("iso-b", spaces.B);

        var listA = await TeamIdsAsync(spaces.A);
        var listB = await TeamIdsAsync(spaces.B);

        listA.ShouldContain(inA);
        listA.ShouldNotContain(inB);
        listB.ShouldContain(inB);
        listB.ShouldNotContain(inA);
        listA.Intersect(listB).ShouldBe(await TeamIdsAsync(0), ignoreOrder: true, customMessage: "only the system teams every space shares appear in both");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesTheLegacyListOfTheSpace_InIdOrder(Credential credential)
    {
        await CreateTeamAsync("listed");

        var legacy = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/teams/list?spaceId=1");
        var canonical = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?spaceId=1&take={PagedRequest.MaxTake}");
        var page = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?spaceId=1&skip=1&take=1");

        var legacyItems = legacy.Data!.AsArray().OrderBy(t => t!["id"]!.GetValue<int>()).Select(t => t!.ToJsonString()).ToList();

        canonical.Data!["items"]!.AsArray().Select(t => t!.ToJsonString()).ShouldBe(legacyItems);
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacyItems.Count);
        page.Data!["items"]!.AsArray().Select(t => t!.ToJsonString()).ShouldBe([legacyItems[1]]);
    }

    [Theory]
    [InlineData("POST", "/api/teams/create", "POST", Base)]
    [InlineData("POST", "/api/teams/1/members/add", "POST", Base + "/1/members")]
    [InlineData("GET", "/api/teams/1/roles", "GET", Base + "/1/role-assignments")]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswersHttp403_WithTheSameEnvelope(string legacyMethod, string legacyPath, string canonicalMethod, string canonicalPath)
    {
        var body = legacyMethod == "POST" ? new { name = "denied", spaceId = 1, userId = 1 } : null;

        var legacy = await _person.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(legacyMethod), legacyPath, body, spaceId: null);
        var canonical = await _person.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(canonicalMethod), canonicalPath, body, spaceId: null);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("GET", "/api/teams/list", "</api/v2/teams>")]
    [InlineData("GET", "/api/teams/1", "</api/v2/teams/1>")]
    [InlineData("GET", "/api/teams/1/members", "</api/v2/teams/1/members>")]
    [InlineData("GET", "/api/teams/1/roles", "</api/v2/teams/1/role-assignments>")]
    [InlineData("POST", "/api/teams/1/roles/987654/scope", "</api/v2/teams/1/role-assignments/987654/scope>")]
    [InlineData("POST", "/api/teams/1/members/remove", "</api/v2/teams/1/members>")]
    public async Task LegacyRoutes_AdvertiseTheirCanonicalSuccessor(string method, string path, string link)
    {
        var answer = await _admin.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method == "POST" ? new { userId = Missing } : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe("@1796169600");
        answer.Header("Link").ShouldBe($"{link}; rel=\"successor-version\"");
    }

    private static object Team(string name, int spaceId = 1) => new { name = $"{name}-{Guid.NewGuid():N}", description = "e2e", spaceId };

    private async Task<int> CreateTeamAsync(string name, int spaceId = 1) => (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, Team(name, spaceId))).Data!["id"]!.GetValue<int>();

    private async Task<List<int>> TeamIdsAsync(int spaceId) => (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?spaceId={spaceId}&take={PagedRequest.MaxTake}")).Data!["items"]!.AsArray().Select(t => t!["id"]!.GetValue<int>()).ToList();

    private async Task<int> RoleIdAsync(string name)
    {
        var roles = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/user-roles?take={PagedRequest.MaxTake}");

        return roles.Data!["items"]!.AsArray().Single(r => r!["name"]!.GetValue<string>() == name)!["id"]!.GetValue<int>();
    }
}
