using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Requests;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: UserRoleController's canonical routes (<c>api/v2/user-roles</c>) and the legacy routes they succeed, over HTTP through the
/// real API host (JWT and API-key authentication, MVC conventions and filters, the Mediator pipeline with authorization and validation) on a
/// TestServer over a real, isolated Postgres database, with an administrator holding the built-in System Administrator role and a person
/// holding none. User roles are system-wide, so there is no space isolation or role-scoped list to prove. A built-in role refuses changes: 409 on
/// the canonical routes, the envelope's 500 with the same message on the legacy routes.
/// </summary>
[Trait("Category", "E2E")]
public class UserRoleCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<UserRoleCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/user-roles";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<UserRoleCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _admin;
    private RoutingCaller _person;

    public UserRoleCanonicalRoutesE2ETests(ApiHostE2EFixture<UserRoleCanonicalRoutesE2ETests> fixture)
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
    public async Task Create_Answers201_WithALocationThatReadsTheRole(Credential credential)
    {
        var canonical = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, Role("created"));
        var legacy = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/userroles/create", Role("created-legacy"));
        var id = canonical.Data!["id"]!.GetValue<int>();

        canonical.Status.ShouldBe(HttpStatusCode.Created, canonical.Raw);
        canonical.Header("Location").ShouldBe($"{Base}/{id}");
        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Data!.AsObject().Select(p => p.Key).ShouldBe(canonical.Data!.AsObject().Select(p => p.Key));

        var read = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, canonical.Header("Location"));
        var readLegacy = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/userroles/{id}");

        read.Status.ShouldBe(HttpStatusCode.OK);
        ServerTimestamps.AtStoredPrecision(read.Data!).ShouldBe(ServerTimestamps.AtStoredPrecision(canonical.Data!));
        read.Raw.ShouldBe(readLegacy.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt, "GET")]
    [InlineData(Credential.ApiKey, "GET")]
    [InlineData(Credential.Jwt, "PUT")]
    [InlineData(Credential.ApiKey, "PUT")]
    [InlineData(Credential.Jwt, "DELETE")]
    [InlineData(Credential.ApiKey, "DELETE")]
    public async Task MissingRole_CanonicalAnswers404_WhereLegacyAnswers200WithCode500(Credential credential, string method)
    {
        var canonical = await _admin.SendAsync(_fixture.Client, credential, new HttpMethod(method), $"{Base}/{Missing}", method == "PUT" ? Role("missing") : null);
        var legacy = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/userroles/{Missing}");

        canonical.Status.ShouldBe(HttpStatusCode.NotFound, canonical.Raw);
        canonical.Code.ShouldBe(404);
        canonical.Body!["msg"]!.GetValue<string>().ShouldBe($"User role {Missing} not found");
        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(500);
    }

    [Fact]
    public async Task Update_TheRouteIdWins_OverTheBodyId()
    {
        var target = await CreateAsync("target");
        var bystander = await CreateAsync("bystander");

        var updated = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"{Base}/{target}", new { id = bystander, name = "renamed", permissions = new[] { "ProjectEdit" } });

        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        (await NameOfAsync(target)).ShouldBe("renamed");
        (await NameOfAsync(bystander)).ShouldStartWith("bystander");
    }

    [Fact]
    public async Task Delete_TheRouteIdWins_OverTheQueryId()
    {
        var target = await CreateAsync("delete-target");
        var bystander = await CreateAsync("delete-bystander");

        var deleted = await _admin.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Delete, $"{Base}/{target}?id={bystander}");

        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{target}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{bystander}")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task BuiltInRole_RefusesChanges_CanonicalAnswers409_WhereLegacyAnswers200WithCode500(string method)
    {
        var canonical = await _admin.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), $"{Base}/1", method == "PUT" ? Role("built-in") : null);
        var legacy = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, method == "PUT" ? "/api/userroles/update" : "/api/userroles/delete", new { id = 1, name = "built-in", permissions = Array.Empty<string>() });

        canonical.Status.ShouldBe(HttpStatusCode.Conflict);
        canonical.Code.ShouldBe(409);
        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(500);
        legacy.Body!["msg"]!.ToJsonString().ShouldBe(canonical.Body!["msg"]!.ToJsonString());
        canonical.Body!["msg"]!.GetValue<string>().ShouldBe(method == "PUT" ? "Cannot modify a built-in role" : "Cannot delete a built-in role");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesTheLegacyList_InIdOrder(Credential credential)
    {
        await CreateAsync("listed");

        var legacy = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/userroles/list");
        var canonical = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take={PagedRequest.MaxTake}");
        var page = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?skip=2&take=1");

        var legacyItems = legacy.Data!.AsArray().OrderBy(r => r!["id"]!.GetValue<int>()).Select(r => r!.ToJsonString()).ToList();

        canonical.Data!["items"]!.AsArray().Select(r => r!.ToJsonString()).ShouldBe(legacyItems);
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacyItems.Count);
        page.Data!["items"]!.AsArray().Select(r => r!.ToJsonString()).ShouldBe([legacyItems[2]]);
    }

    [Theory]
    [InlineData("GET", "/api/userroles/list", "GET", Base)]
    [InlineData("GET", "/api/userroles/1", "GET", Base + "/1")]
    [InlineData("POST", "/api/userroles/delete", "DELETE", Base + "/1")]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswersHttp403_WithTheSameEnvelope(string legacyMethod, string legacyPath, string canonicalMethod, string canonicalPath)
    {
        var legacy = await _person.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(legacyMethod), legacyPath, legacyMethod == "POST" ? new { id = 1 } : null, spaceId: null);
        var canonical = await _person.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(canonicalMethod), canonicalPath, spaceId: null);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("GET", "/api/userroles/list", "</api/v2/user-roles>")]
    [InlineData("GET", "/api/userroles/1", "</api/v2/user-roles/1>")]
    [InlineData("POST", "/api/userroles/update", "</api/v2/user-roles>")]
    [InlineData("POST", "/api/userroles/delete", "</api/v2/user-roles>")]
    public async Task LegacyRoutes_AdvertiseTheirCanonicalSuccessor(string method, string path, string link)
    {
        var answer = await _admin.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method == "POST" ? new { id = Missing, name = "missing" } : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe("@1796169600");
        answer.Header("Link").ShouldBe($"{link}; rel=\"successor-version\"");
    }

    private static object Role(string name) => new { name = $"{name}-{Guid.NewGuid():N}", description = "e2e", permissions = new[] { "ProjectView" } };

    private async Task<int> CreateAsync(string name) => (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, Role(name))).Data!["id"]!.GetValue<int>();

    private async Task<string> NameOfAsync(int id) => (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{id}")).Data!["name"]!.GetValue<string>();
}
