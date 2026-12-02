using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Squid.Api.OpenApi;
using Squid.Core.Persistence.Db;
using Squid.E2ETests.OpenApi;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account;
using Squid.Core.Services.Machines;
using Squid.Message.Constants;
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

        var key = await SendAsync(_admin.Jwt, HttpMethod.Post, $"/api/v2/users/{serviceId}/api-keys", new { purpose, expiresInDays = 30 });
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
        (await SendAsync(_alice.Jwt, HttpMethod.Post, $"/api/v2/users/{_bob.Id}/api-keys", new { purpose = "impersonate bob" })).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(_alice.Jwt, HttpMethod.Get, "/api/v2/api-keys")).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(_admin.Jwt, HttpMethod.Post, $"/api/v2/users/{_bob.Id}/api-keys", new { purpose = "impersonate bob" })).Status.ShouldBe(HttpStatusCode.Forbidden, "nobody, not even an administrator, mints a key that acts as another person");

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

    [Fact]
    public async Task CanonicalSurface_SpeaksOneVocabulary_WhileLegacyShapesStayAsTheyWere()
    {
        string[] itemShape = ["createdDate", "expiresAt", "hint", "id", "isExpired", "kind", "lastUsedAt", "ownerDisplayName", "ownerIsServiceAccount", "ownerUserId", "purpose"];
        var purpose = $"shape {Guid.NewGuid():N}";

        var created = await SendAsync(_alice.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose });
        var mine = await SendAsync(_alice.Jwt, HttpMethod.Get, "/api/v2/users/me/api-keys");
        var all = await SendAsync(_admin.Jwt, HttpMethod.Get, $"/api/v2/api-keys?purpose={purpose}");
        var legacyCreated = await SendAsync(_alice.Jwt, HttpMethod.Post, "/auth/api-keys", new { description = "legacy shape" });
        var legacyList = await SendAsync(_alice.Jwt, HttpMethod.Get, "/auth/api-keys");

        KeysOf(created.Body["data"]).ShouldBe(itemShape.Append("apiKey").OrderBy(k => k, StringComparer.Ordinal).ToArray());
        created.Body["data"]!["purpose"]!.GetValue<string>().ShouldBe(purpose);
        KeysOf(mine.Body["data"]!["items"]![0]).ShouldBe(itemShape);
        KeysOf(all.Body["data"]!["items"]![0]).ShouldBe(itemShape);
        KeysOf(legacyCreated.Body["data"]).ShouldBe(["apiKey", "description", "id"]);
        KeysOf(legacyList.Body["data"]!["apiKeys"]![0]).ShouldBe(["createdDate", "description", "expiresAt", "hint", "id", "isExpired", "lastUsedAt", "maskedKey"]);
    }

    [Theory]
    [InlineData("GET", "/auth/api-keys", true)]
    [InlineData("POST", "/auth/api-keys", true)]
    [InlineData("DELETE", "/auth/api-keys/987654", true)]   // the successor's {id} is a different route value, so the link stops before it
    [InlineData("GET", "/auth/me", false)]                  // the rest of AccountController is not migrated and advertises nothing
    [InlineData("GET", "/api/v2/users/me/api-keys", false)]
    public async Task LegacyKeyRoutes_PointAtTheirMeSuccessors_AndNothingElseOfAccountControllerDoes(string method, string path, bool expectedLegacy)
    {
        var response = await SendRawAsync(_alice.Jwt, new HttpMethod(method), path, method == "POST" ? new { description = "headers" } : null);

        HeaderOf(response, "Deprecation").ShouldBe(expectedLegacy ? "@1795910400" : null);
        HeaderOf(response, "Link").ShouldBe(expectedLegacy ? "</api/v2/users/me/api-keys>; rel=\"successor-version\"" : null);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, "the legacy answer itself is unchanged");
    }

    [Theory]
    [InlineData("get", "/auth/api-keys", "get", "/api/v2/users/me/api-keys")]
    [InlineData("post", "/auth/api-keys", "post", "/api/v2/users/me/api-keys")]
    [InlineData("delete", "/auth/api-keys/{apiKeyId}", "delete", "/api/v2/users/me/api-keys/{id}")]
    public async Task ServedDocuments_MarkTheLegacyKeyRoutesDeprecated_WithTheirMeSuccessor(string legacyMethod, string legacyPath, string successorMethod, string successorPath)
    {
        var v1 = JsonNode.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Full))!;
        var v2 = JsonNode.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Canonical))!;
        var legacy = v1["paths"]![legacyPath]![legacyMethod]!;
        var successor = v2["paths"]![successorPath]![successorMethod]!;

        legacy["deprecated"]!.GetValue<bool>().ShouldBeTrue();
        legacy[RouteRoleFilter.SuccessorExtension]!.GetValue<string>().ShouldBe(successor["operationId"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("get", "/api/v2/users/me/api-keys", "ListUserApiKeysRequest", "UserView", true)]
    [InlineData("get", "/api/v2/users/{userId}/api-keys", "ListUserApiKeysRequest", "UserView", true)]
    [InlineData("post", "/api/v2/users/me/api-keys", "CreateUserApiKeyCommand", "UserEdit", true)]
    [InlineData("post", "/api/v2/users/{userId}/api-keys", "CreateUserApiKeyCommand", "UserEdit", true)]
    [InlineData("delete", "/api/v2/users/me/api-keys/{id}", "DeleteUserApiKeyCommand", "UserEdit", true)]
    [InlineData("delete", "/api/v2/users/{userId}/api-keys/{id}", "DeleteUserApiKeyCommand", "UserEdit", true)]
    [InlineData("get", "/api/v2/api-keys", "ListApiKeysRequest", "UserView", false)]
    public async Task ServedCanonicalDocument_NamesEachKeyOperationsMessage_AndWhetherItsPermissionIsWaivedForTheCaller(string method, string path, string message, string permission, bool unlessSelf)
    {
        var operation = JsonNode.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Canonical))!["paths"]![path]![method]!;
        var declared = operation[PermissionsFilter.Extension]!.AsArray().Single()!;

        operation[MessageFilter.Extension]!["name"]!.GetValue<string>().ShouldBe(message, "the me action delegates to the {userId} action, but must still bind its message itself");
        operation[MessageFilter.Extension]!["source"]!.GetValue<string>().ShouldBe(OperationMessage.BoundSource);
        declared["name"]!.GetValue<string>().ShouldBe(permission);
        (declared["unlessSelf"]?.GetValue<bool>() ?? false).ShouldBe(unlessSelf, "a client must know the permission is waived for the caller's own keys");
    }

    [Fact]
    public async Task LegacyRevoke_AnotherUsersKey_AnswersExactlyLikeAMissingId_AndOwnKeyStillRevokes()
    {
        const int missingId = 987654;
        var aliceKey = await CreateMyKeyAsync(_alice, "alice legacy");
        var bobKey = await CreateMyKeyAsync(_bob, "bob legacy");

        var notYours = await SendAsync(_alice.Jwt, HttpMethod.Delete, $"/auth/api-keys/{bobKey.Id}");
        var missing = await SendAsync(_alice.Jwt, HttpMethod.Delete, $"/auth/api-keys/{missingId}");

        notYours.Status.ShouldBe(missing.Status);
        notYours.Raw.ShouldBe(missing.Raw.Replace(missingId.ToString(), bobKey.Id.ToString()), "no oracle: someone else's key and a missing id answer the same");
        (await SendWithKeyAsync(bobKey.Raw, HttpMethod.Get, "/api/v2/users/me/api-keys")).Status.ShouldBe(HttpStatusCode.OK, "bob's key survives");

        var own = await SendAsync(_alice.Jwt, HttpMethod.Delete, $"/auth/api-keys/{aliceKey.Id}");
        own.Body["code"]!.GetValue<int>().ShouldBe(200);
        (await SendWithKeyAsync(aliceKey.Raw, HttpMethod.Get, "/api/v2/users/me/api-keys")).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task LegacyCreate_ABootstrapKeyHolderCannotMintAKeyForTheInternalUser_ButAPersonOnTheirOwnKeyCan()
    {
        var bootstrapKey = await CreateBootstrapKeyAsync();

        var minted = await SendWithKeyAsync(bootstrapKey, HttpMethod.Post, "/auth/api-keys", new { description = "survives rotation" });
        minted.Body["code"]!.GetValue<int>().ShouldBe(403, minted.Raw);
        minted.Raw.ShouldNotContain("\"apiKey\":\"API-");
        (await SendWithKeyAsync(bootstrapKey, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = "survives rotation" })).Status.ShouldBe(HttpStatusCode.Forbidden);

        var aliceKey = await CreateMyKeyAsync(_alice, "automation");
        var rotated = await SendWithKeyAsync(aliceKey.Raw, HttpMethod.Post, "/auth/api-keys", new { description = "automation (rotated)" });
        rotated.Body["code"]!.GetValue<int>().ShouldBe(200, rotated.Raw);
        (await SendWithKeyAsync(rotated.Body["data"]!["apiKey"]!.GetValue<string>(), HttpMethod.Get, "/api/v2/users/me/api-keys")).Status.ShouldBe(HttpStatusCode.OK, "a person's automation rotating its own key must keep working");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static string HeaderOf(HttpResponseMessage response, string name) => response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    private async Task<HttpResponseMessage> SendRawAsync(string jwt, HttpMethod method, string path, object body)
    {
        var request = new HttpRequestMessage(method, path);

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        return await _fixture.Client.SendAsync(request);
    }

    private static string[] KeysOf(JsonNode node) => node!.AsObject().Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();

    private async Task<string> CreateBootstrapKeyAsync()
    {
        if (await _fixture.GetUserByIdAsync(CurrentUsers.InternalUser.Id) == null)
            await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => { await repository.InsertAsync(new UserAccount { Id = CurrentUsers.InternalUser.Id, UserName = CurrentUsers.InternalUser.Name, NormalizedUserName = CurrentUsers.InternalUser.Name.ToUpperInvariant(), DisplayName = CurrentUsers.InternalUser.Name, PasswordHash = string.Empty, IsSystem = true }); await unitOfWork.SaveChangesAsync(); });

        await _fixture.Run<IAccountService>(s => s.DisableApiKeysByDescriptionAsync(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription));

        return (await _fixture.Run<IAccountService, Squid.Message.Commands.Account.CreateApiKeyResponseData>(s => s.CreateApiKeyAsync(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription))).ApiKey;
    }

    private sealed record Caller(int Id, string UserName, string Jwt);

    private sealed record CreatedKey(int Id, string Raw);

    private sealed record ApiResponse(HttpStatusCode Status, string Raw, JsonNode Body);

    private async Task<CreatedKey> CreateMyKeyAsync(Caller caller, string purpose)
    {
        var response = await SendAsync(caller.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose });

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
