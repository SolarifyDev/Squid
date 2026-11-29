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

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High fidelity: service accounts and per-user API keys driven over HTTP through the real API host (Program host builder + Startup:
/// JWT and API-key authentication with the real Redis cache, MVC canonical-route conventions and filters, the Mediator pipeline with
/// authorization, space membership and validation) on a TestServer over a real, isolated Postgres database. The administrator holds the
/// real System Administrator role; the service account gets the real Agent Publisher role through the team endpoints, as an operator would.
/// The only shortcut is seeding the administrator itself (no endpoint can create the first one).
/// </summary>
[Trait("Category", "E2E")]
public class ServiceAccountApiKeysE2ETests : IClassFixture<ApiHostE2EFixture<ServiceAccountApiKeysE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const string Password = "123456";
    private const string ApiKeyHeader = "X-API-KEY";

    private readonly ApiHostE2EFixture<ServiceAccountApiKeysE2ETests> _fixture;

    private Caller _admin;
    private Caller _alice;
    private Caller _bob;

    public ServiceAccountApiKeysE2ETests(ApiHostE2EFixture<ServiceAccountApiKeysE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _admin = await CreateAdministratorAsync();
        _alice = await CreatePersonAsync("alice");
        _bob = await CreatePersonAsync("bob");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task OperatorFlow_ServiceAccountPublishesWithItsKey_CannotLogIn_AndStopsTheMomentTheKeyIsRevoked()
    {
        var serviceName = $"publisher-{Guid.NewGuid():N}";
        var purpose = $"Publisher CI {Guid.NewGuid():N}";

        var created = await SendAsync(_admin.Jwt, HttpMethod.Post, "/api/v2/users", new { userName = serviceName, displayName = "CI publisher", isService = true });
        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);
        created.Body["data"]!["userAccount"]!["isService"]!.GetValue<bool>().ShouldBeTrue();
        var serviceId = created.Body["data"]!["userAccount"]!["id"]!.GetValue<int>();

        await GrantAgentPublisherThroughTheTeamEndpointsAsync(serviceId);

        var key = await SendAsync(_admin.Jwt, HttpMethod.Post, $"/api/v2/users/{serviceId}/api-keys", new { description = purpose, expiresInDays = 30 });
        key.Status.ShouldBe(HttpStatusCode.OK, key.Raw);
        var rawKey = key.Body["data"]!["apiKey"]!.GetValue<string>();
        var keyId = key.Body["data"]!["id"]!.GetValue<int>();
        key.Body["data"]!["expiresAt"].ShouldNotBeNull();
        key.Body["data"]!["hint"]!.GetValue<string>().ShouldBe(rawKey[..8]);

        (await SendWithKeyAsync(rawKey, HttpMethod.Get, "/api/v2/target-tags")).Status.ShouldBe(HttpStatusCode.OK, "Agent Publisher grants MachineView");
        var refused = await SendWithKeyAsync(rawKey, HttpMethod.Post, "/api/v2/target-tags", new { name = $"tag-{Guid.NewGuid():N}" });
        refused.Status.ShouldBe(HttpStatusCode.Forbidden, refused.Raw);
        refused.Body["missingPermission"]!.GetValue<string>().ShouldBe("MachineEdit");

        var serviceLogin = await SendAsync(null, HttpMethod.Post, "/auth/login", new { userName = serviceName, password = Password });
        var wrongPassword = await SendAsync(null, HttpMethod.Post, "/auth/login", new { userName = _bob.UserName, password = "not-the-password" });
        serviceLogin.Body["code"]!.GetValue<int>().ShouldBe(401);
        serviceLogin.Raw.ShouldBe(wrongPassword.Raw, "a service account must be refused exactly like a wrong password");

        var listed = await SendAsync(_admin.Jwt, HttpMethod.Get, $"/api/v2/api-keys?purpose={Uri.EscapeDataString(purpose.ToUpperInvariant())}");
        listed.Status.ShouldBe(HttpStatusCode.OK, listed.Raw);
        listed.Body["data"]!["totalCount"]!.GetValue<int>().ShouldBe(1);
        var item = listed.Body["data"]!["items"]![0]!.AsObject();
        item["id"]!.GetValue<int>().ShouldBe(keyId);
        item["ownerUserId"]!.GetValue<int>().ShouldBe(serviceId);
        item["ownerDisplayName"]!.GetValue<string>().ShouldBe("CI publisher");
        item["ownerIsServiceAccount"]!.GetValue<bool>().ShouldBeTrue();
        item["purpose"]!.GetValue<string>().ShouldBe(purpose);
        item["lastUsedAt"].ShouldNotBeNull("the key was just used");
        item.Select(p => p.Key).ShouldNotContain("apiKey");
        listed.Raw.ShouldNotContain(rawKey);

        (await SendAsync(_admin.Jwt, HttpMethod.Delete, $"/api/v2/users/{serviceId}/api-keys/{keyId}")).Status.ShouldBe(HttpStatusCode.OK);

        (await SendWithKeyAsync(rawKey, HttpMethod.Get, "/api/v2/target-tags")).Status.ShouldBe(HttpStatusCode.Unauthorized, "a revoked key must stop working at once, cached identity or not");
    }

    [Fact]
    public async Task Person_ManagesOwnKeysThroughMe_TheRawKeyIsReturnedOnce_AndAnotherUsersKeysAreOutOfReach()
    {
        var aliceKey = await CreateMyKeyAsync(_alice, "alice laptop");
        var bobKey = await CreateMyKeyAsync(_bob, "bob laptop");

        var mine = await SendAsync(_alice.Jwt, HttpMethod.Get, "/api/v2/users/me/api-keys");
        mine.Status.ShouldBe(HttpStatusCode.OK);
        mine.Body["data"]!["items"]!.AsArray().Select(k => k!["id"]!.GetValue<int>()).ShouldBe([aliceKey.Id]);
        mine.Body["data"]!["items"]![0]!.AsObject().Select(p => p.Key).ShouldNotContain("apiKey");
        mine.Raw.ShouldNotContain(aliceKey.Raw);

        (await SendWithKeyAsync(aliceKey.Raw, HttpMethod.Get, "/api/v2/users/me/api-keys")).Status.ShouldBe(HttpStatusCode.OK, "the new key authenticates");

        (await SendAsync(_alice.Jwt, HttpMethod.Get, $"/api/v2/users/{_bob.Id}/api-keys")).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(_alice.Jwt, HttpMethod.Delete, $"/api/v2/users/{_bob.Id}/api-keys/{bobKey.Id}")).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(_alice.Jwt, HttpMethod.Post, $"/api/v2/users/{_bob.Id}/api-keys", new { description = "impersonate bob" })).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(_alice.Jwt, HttpMethod.Get, "/api/v2/api-keys")).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(_admin.Jwt, HttpMethod.Post, $"/api/v2/users/{_bob.Id}/api-keys", new { description = "impersonate bob" })).Status.ShouldBe(HttpStatusCode.Forbidden, "nobody, not even an administrator, mints a key that acts as another person");

        (await SendAsync(_alice.Jwt, HttpMethod.Delete, $"/api/v2/users/me/api-keys/{bobKey.Id}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(_alice.Jwt, HttpMethod.Delete, $"/api/v2/users/{_alice.Id}/api-keys/{bobKey.Id}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(_admin.Jwt, HttpMethod.Delete, $"/api/v2/users/me/api-keys/{bobKey.Id}?userId={_bob.Id}")).Status.ShouldBe(HttpStatusCode.NotFound, "me always means the caller, whatever the query string names");
        (await SendWithKeyAsync(bobKey.Raw, HttpMethod.Get, "/api/v2/users/me/api-keys")).Status.ShouldBe(HttpStatusCode.OK, "bob's key survives every attempt");

        (await SendAsync(_alice.Jwt, HttpMethod.Delete, $"/api/v2/users/me/api-keys/{aliceKey.Id}")).Status.ShouldBe(HttpStatusCode.OK);
        (await SendWithKeyAsync(aliceKey.Raw, HttpMethod.Get, "/api/v2/users/me/api-keys")).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Administrator_ListsAndRevokesAnotherPersonsKey()
    {
        var bobKey = await CreateMyKeyAsync(_bob, "bob ci");

        var listed = await SendAsync(_admin.Jwt, HttpMethod.Get, $"/api/v2/users/{_bob.Id}/api-keys");
        listed.Body["data"]!["items"]!.AsArray().Select(k => k!["id"]!.GetValue<int>()).ShouldContain(bobKey.Id);

        (await SendAsync(_admin.Jwt, HttpMethod.Delete, $"/api/v2/users/{_bob.Id}/api-keys/{bobKey.Id}")).Status.ShouldBe(HttpStatusCode.OK);
        (await SendWithKeyAsync(bobKey.Raw, HttpMethod.Get, "/api/v2/users/me/api-keys")).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await SendAsync(_admin.Jwt, HttpMethod.Get, "/api/v2/users/424242/api-keys")).Status.ShouldBe(HttpStatusCode.NotFound);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private sealed record Caller(int Id, string UserName, string Jwt);

    private sealed record CreatedKey(int Id, string Raw);

    private sealed record ApiResponse(HttpStatusCode Status, string Raw, JsonNode Body);

    private async Task<CreatedKey> CreateMyKeyAsync(Caller caller, string description)
    {
        var response = await SendAsync(caller.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { description });

        response.Status.ShouldBe(HttpStatusCode.OK, response.Raw);

        return new CreatedKey(response.Body["data"]!["id"]!.GetValue<int>(), response.Body["data"]!["apiKey"]!.GetValue<string>());
    }

    private async Task GrantAgentPublisherThroughTheTeamEndpointsAsync(int userId)
    {
        var team = await SendAsync(_admin.Jwt, HttpMethod.Post, "/api/teams/create", new { name = $"publishers-{Guid.NewGuid():N}", spaceId = SpaceId });
        var teamId = team.Body["data"]!["id"]!.GetValue<int>();
        var roleId = await AgentPublisherRoleIdAsync();

        (await SendAsync(_admin.Jwt, HttpMethod.Post, $"/api/teams/{teamId}/members/add", new { userId })).Body["code"]!.GetValue<int>().ShouldBe(200);
        (await SendAsync(_admin.Jwt, HttpMethod.Post, $"/api/teams/{teamId}/roles/assign", new { userRoleId = roleId, spaceId = SpaceId })).Body["code"]!.GetValue<int>().ShouldBe(200);
    }

    private async Task<int> AgentPublisherRoleIdAsync()
    {
        var roles = await SendAsync(_admin.Jwt, HttpMethod.Get, "/api/userroles/list");

        return roles.Body["data"]!.AsArray().Single(r => r!["name"]!.GetValue<string>() == BuiltInRoles.AgentPublisher.Name)!["id"]!.GetValue<int>();
    }

    private async Task<Caller> CreatePersonAsync(string prefix)
    {
        var userName = $"{prefix}-{Guid.NewGuid():N}";
        var user = await _fixture.CreateUserAsync(userName, Password);

        return new Caller(user.UserAccount.Id, userName, (await _fixture.LoginAsync(userName, Password)).AccessToken);
    }

    private async Task<Caller> CreateAdministratorAsync()
    {
        var person = await CreatePersonAsync("admin");

        await _fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>((teams, roles, scopedRoles) => GrantAdministratorAsync(teams, roles, scopedRoles, person.Id));
        await _fixture.Run<IUserRoleDataProvider>(EnsureBuiltInRolesAsync);

        return person;
    }

    private static async Task GrantAdministratorAsync(ITeamDataProvider teams, IUserRoleDataProvider roles, IScopedUserRoleDataProvider scopedRoles, int userId)
    {
        var team = new Team { Name = $"administrators-{userId}", SpaceId = SpaceId };

        await teams.AddAsync(team);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });

        await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = (await EnsureRoleAsync(roles, BuiltInRoles.SystemAdministrator)).Id, SpaceId = null });
        await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = (await EnsureRoleAsync(roles, BuiltInRoles.SpaceOwner)).Id, SpaceId = SpaceId });
    }

    private static async Task EnsureBuiltInRolesAsync(IUserRoleDataProvider roles)
    {
        foreach (var definition in BuiltInRoles.All) await EnsureRoleAsync(roles, definition);
    }

    private static async Task<UserRole> EnsureRoleAsync(IUserRoleDataProvider roles, BuiltInRoleDefinition definition)
    {
        var existing = await roles.GetByNameAsync(definition.Name);

        if (existing != null) return existing;

        var role = new UserRole { Name = definition.Name, Description = definition.Description, IsBuiltIn = true };

        await roles.AddAsync(role);
        await roles.SetPermissionsAsync(role.Id, definition.Permissions.Select(p => p.ToString()).ToList());

        return role;
    }

    private Task<ApiResponse> SendWithKeyAsync(string apiKey, HttpMethod method, string path, object body = null) => SendAuthenticatedAsync(request => request.Headers.Add(ApiKeyHeader, apiKey), method, path, body);

    private Task<ApiResponse> SendAsync(string jwt, HttpMethod method, string path, object body = null) => SendAuthenticatedAsync(request => { if (jwt != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt); }, method, path, body);

    private async Task<ApiResponse> SendAuthenticatedAsync(Action<HttpRequestMessage> authenticate, HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, path);

        authenticate(request);
        request.Headers.Add("X-Space-Id", SpaceId.ToString());

        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new ApiResponse(response.StatusCode, raw, string.IsNullOrWhiteSpace(raw) ? null : JsonNode.Parse(raw));
    }
}
