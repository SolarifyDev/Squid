using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High fidelity: the production API host (Program host builder + Startup: authentication, MVC, global exception filter) on a TestServer
/// over a real, isolated Postgres database and real Redis, through the existing routes with an API key and with a JWT, every request
/// carrying <c>X-Space-Id: 1</c>. Deployment accounts, external feeds and lifecycles belong to a space only: a user whose only role is in
/// space 1 gets envelope code 404 (HTTP 200) for space 2's account, feed and lifecycle by id, including a feed search that would otherwise
/// query the feed with space 2's stored credentials; a user with roles in both spaces and a system administrator reach them.
/// </summary>
[Trait("Category", "E2E")]
public class SpaceLevelResourceApiE2ETests : IClassFixture<ApiHostE2EFixture<SpaceLevelResourceApiE2ETests>>, IAsyncLifetime
{
    private const string ApiKeyHeader = "X-API-KEY";
    private const string Password = "123456";

    public enum Credential { ApiKey, Jwt }

    public enum Caller { SpaceOne, BothSpaces, Administrator }

    private sealed record Login(string ApiKey, string Jwt);

    private sealed record Resources(int Account, int Feed, int Lifecycle);

    private static Resources _spaceTwo;
    private static Dictionary<Caller, Login> _logins;

    private readonly ApiHostE2EFixture<SpaceLevelResourceApiE2ETests> _fixture;

    public SpaceLevelResourceApiE2ETests(ApiHostE2EFixture<SpaceLevelResourceApiE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _spaceTwo ??= await SeedResourcesAsync(2);
        _logins ??= await LoginsAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.ApiKey)]
    [InlineData(Credential.Jwt)]
    public async Task SpaceOneUser_CannotReachSpaceTwoAccountsFeedsOrLifecycles(Credential credential)
    {
        (await PostAsync(Caller.SpaceOne, credential, "api/deployment-accounts/delete", new { Ids = new[] { _spaceTwo.Account } })).ShouldBeRefused("delete account");
        (await PostAsync(Caller.SpaceOne, credential, "api/external-feeds/delete", new { Ids = new[] { _spaceTwo.Feed } })).ShouldBeRefused("delete feed");
        (await GetAsync(Caller.SpaceOne, credential, $"api/external-feeds/search-packages?feedId={_spaceTwo.Feed}&query=pkg")).ShouldBeRefused("search another space's feed");
        (await PostAsync(Caller.SpaceOne, credential, "api/external-feeds/package-notes", new { Packages = new[] { new { FeedId = _spaceTwo.Feed, PackageId = "pkg", Version = "1.0.0" } } })).ShouldBeRefused("package notes from another space's feed");
        (await PostAsync(Caller.SpaceOne, credential, "api/lifecycles/delete", new { Ids = new[] { _spaceTwo.Lifecycle } })).ShouldBeRefused("delete lifecycle");
    }

    [Theory]
    [InlineData(Caller.BothSpaces, Credential.ApiKey)]
    [InlineData(Caller.BothSpaces, Credential.Jwt)]
    [InlineData(Caller.Administrator, Credential.ApiKey)]
    [InlineData(Caller.Administrator, Credential.Jwt)]
    public async Task UserAllowedInSpaceTwo_ReachesItsAccountsFeedsAndLifecycles_WhileTheHeaderNamesSpaceOne(Caller caller, Credential credential)
    {
        var own = await SeedResourcesAsync(2);

        (await PostAsync(caller, credential, "api/deployment-accounts/delete", new { Ids = new[] { own.Account } })).ShouldSucceed("delete account");
        (await PostAsync(caller, credential, "api/external-feeds/delete", new { Ids = new[] { own.Feed } })).ShouldSucceed("delete feed");
        (await PostAsync(caller, credential, "api/lifecycles/delete", new { Ids = new[] { own.Lifecycle } })).ShouldSucceed("delete lifecycle");
    }

    // ── HTTP ─────────────────────────────────────────────────────────────────────────────────────

    private async Task<SpaceLevelEnvelope> PostAsync(Caller caller, Credential credential, string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/" + path) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        return await SendAsync(caller, credential, request);
    }

    private Task<SpaceLevelEnvelope> GetAsync(Caller caller, Credential credential, string path) => SendAsync(caller, credential, new HttpRequestMessage(HttpMethod.Get, "/" + path));

    private async Task<SpaceLevelEnvelope> SendAsync(Caller caller, Credential credential, HttpRequestMessage request)
    {
        var login = _logins[caller];

        request.Headers.Add("X-Space-Id", "1");

        if (credential == Credential.ApiKey) request.Headers.Add(ApiKeyHeader, login.ApiKey);
        else request.Headers.Authorization = new AuthenticationHeaderValue(JwtBearerDefaults.AuthenticationScheme, login.Jwt);

        var response = await _fixture.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        return new SpaceLevelEnvelope(response.StatusCode, JsonDocument.Parse(body).RootElement.GetProperty("code").GetInt32(), body);
    }

    // ── World ────────────────────────────────────────────────────────────────────────────────────

    private async Task<Resources> SeedResourcesAsync(int spaceId)
    {
        var suffix = Guid.NewGuid().ToString("N");
        Resources resources = null;

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var account = await InsertAsync(repository, unitOfWork, new DeploymentAccount { Name = $"account-{suffix}", Slug = $"account-{suffix}", AccountType = AccountType.UsernamePassword, SpaceId = spaceId });
            var feed = await InsertAsync(repository, unitOfWork, new ExternalFeed { FeedType = "NuGet", FeedUri = "https://feed.invalid/v3/index.json", Username = "user", Password = $"secret-{suffix}", Name = $"feed-{suffix}", Slug = $"feed-{suffix}", SpaceId = spaceId, LastModifiedDate = DateTimeOffset.UtcNow });
            var lifecycle = await InsertAsync(repository, unitOfWork, new Lifecycle { Name = $"lifecycle-{suffix}", Slug = $"lifecycle-{suffix}", SpaceId = spaceId });

            resources = new Resources(account.Id, feed.Id, lifecycle.Id);
        });

        return resources;
    }

    private async Task<Dictionary<Caller, Login>> LoginsAsync()
    {
        var logins = new Dictionary<Caller, Login>();

        foreach (var caller in Enum.GetValues<Caller>()) logins[caller] = await CallerAsync(caller, Guid.NewGuid().ToString("N"));

        return logins;
    }

    private async Task<Login> CallerAsync(Caller caller, string suffix)
    {
        var user = await _fixture.CreateUserAsync($"{caller}-{suffix}", Password);
        var login = await _fixture.LoginAsync(user.UserAccount.UserName, Password);
        var apiKey = $"{caller}-key-{suffix}";

        await _fixture.AddApiKeyAsync(user.UserAccount.Id, apiKey);
        await GrantAsync(user.UserAccount.Id, caller, suffix);

        return new Login(apiKey, login.AccessToken);
    }

    private async Task GrantAsync(int userId, Caller caller, string suffix)
    {
        await _fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var team = new Team { Name = $"{caller}-team-{suffix}", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });

            var role = new UserRole { Name = $"{caller}-role-{suffix}", IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, PermissionsOf(caller).Select(p => p.ToString()).ToList());

            foreach (var spaceId in SpacesOf(caller)) await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = spaceId });
        });
    }

    private static IEnumerable<Permission> PermissionsOf(Caller caller) => caller == Caller.Administrator ? BuiltInRoles.SystemAdministrator.Permissions : Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem);

    private static int?[] SpacesOf(Caller caller) => caller switch
    {
        Caller.SpaceOne => [1],
        Caller.BothSpaces => [1, 2],
        _ => [null]
    };

    private static async Task<T> InsertAsync<T>(IRepository repository, IUnitOfWork unitOfWork, T entity) where T : class, Squid.Core.Persistence.Entities.IEntity
    {
        await repository.InsertAsync(entity);
        await unitOfWork.SaveChangesAsync();

        return entity;
    }
}

internal sealed record SpaceLevelEnvelope(HttpStatusCode HttpStatus, int Code, string Body)
{
    public void ShouldBeRefused(string what)
    {
        Code.ShouldBe(404, customMessage: $"{what}: {Body}");
        HttpStatus.ShouldBe(HttpStatusCode.OK, customMessage: $"{what}: refusals keep travelling as the existing HTTP 200 envelope");
    }

    public void ShouldSucceed(string what) => Code.ShouldBe(200, customMessage: $"{what}: {Body}");
}
