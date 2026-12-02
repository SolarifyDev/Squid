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
/// over a real, isolated Postgres database and real Redis, driving the real mediator pipeline, space-scope and authorization middleware,
/// resolvers and space cache, through the existing routes with an API key and with a JWT. Every request carries <c>X-Space-Id: 1</c>, as
/// the web UI does from whatever space it last showed. A user whose only role is in space 1 cannot read or modify space 2's project,
/// release or task by id (envelope code 404 when the route names space 1, 403 on the global task routes, which name no space; HTTP stays
/// 200 on these legacy routes); a user with roles in both spaces and a system administrator can; and a user whose only role is in space 2
/// keeps reading space 2's task on the global task routes while the header names space 1.
/// </summary>
[Trait("Category", "E2E")]
public class CrossSpaceApiE2ETests : IClassFixture<ApiHostE2EFixture<CrossSpaceApiE2ETests>>, IAsyncLifetime
{
    private const string ApiKeyHeader = "X-API-KEY";
    private const string Password = "123456";

    public enum Credential { ApiKey, Jwt }

    public enum Caller { SpaceOne, BothSpaces, Administrator, SpaceTwoOnly }

    private sealed record Login(string ApiKey, string Jwt);

    private sealed record World(int Project2, int Group2, int Lifecycle2, int Release2, int Task2, Dictionary<Caller, Login> Logins);

    private static World _world;

    private readonly ApiHostE2EFixture<CrossSpaceApiE2ETests> _fixture;

    public CrossSpaceApiE2ETests(ApiHostE2EFixture<CrossSpaceApiE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync() => _world ??= await SeedAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.ApiKey)]
    [InlineData(Credential.Jwt)]
    public async Task SpaceOneUser_CannotReachSpaceTwoResourcesById(Credential credential)
    {
        (await GetAsync(Caller.SpaceOne, credential, $"api/projects/detail/{_world.Project2}")).ShouldBeRefused(404, "read project");
        (await GetAsync(Caller.SpaceOne, credential, $"api/releases/{_world.Release2}")).ShouldBeRefused(404, "read release");
        (await PostAsync(Caller.SpaceOne, credential, "api/projects/update", ProjectEdit("hijacked"))).ShouldBeRefused(404, "modify project");
        (await PostAsync(Caller.SpaceOne, credential, "api/releases/delete", new { ReleaseId = _world.Release2 })).ShouldBeRefused(404, "delete release");
        (await GetAsync(Caller.SpaceOne, credential, $"api/tasks/{_world.Task2}")).ShouldBeRefused(403, "read task");
        (await PostAsync(Caller.SpaceOne, credential, $"api/tasks/{_world.Task2}/cancel", new { })).ShouldBeRefused(403, "cancel task");
    }

    [Theory]
    [InlineData(Caller.BothSpaces, Credential.ApiKey)]
    [InlineData(Caller.BothSpaces, Credential.Jwt)]
    [InlineData(Caller.Administrator, Credential.ApiKey)]
    [InlineData(Caller.Administrator, Credential.Jwt)]
    public async Task UserAllowedInSpaceTwo_ReachesItsResourcesById_WhileTheHeaderNamesSpaceOne(Caller caller, Credential credential)
    {
        (await GetAsync(caller, credential, $"api/projects/detail/{_world.Project2}")).ShouldSucceed("read project");
        (await GetAsync(caller, credential, $"api/releases/{_world.Release2}")).ShouldSucceed("read release");
        (await PostAsync(caller, credential, "api/projects/update", ProjectEdit($"edited-{caller}-{credential}"))).ShouldSucceed("modify project");
        (await GetAsync(caller, credential, $"api/tasks/{_world.Task2}")).ShouldSucceed("read task");
    }

    [Theory]
    [InlineData(Credential.ApiKey)]
    [InlineData(Credential.Jwt)]
    public async Task GlobalTaskRoutes_KeepWorking_ForAUserWithARoleInTheTasksSpace_WhileTheHeaderNamesAnother(Credential credential)
    {
        (await GetAsync(Caller.SpaceTwoOnly, credential, $"api/tasks/{_world.Task2}")).ShouldSucceed("task");
        (await GetAsync(Caller.SpaceTwoOnly, credential, $"api/tasks/{_world.Task2}/details")).ShouldSucceed("task details");
        (await GetAsync(Caller.SpaceTwoOnly, credential, $"api/tasks/{_world.Task2}/logs")).ShouldSucceed("task logs");
    }

    // ── HTTP ─────────────────────────────────────────────────────────────────────────────────────

    private object ProjectEdit(string name) => new { Id = _world.Project2, Project = new { Name = name, Slug = name, ProjectGroupId = _world.Group2, LifecycleId = _world.Lifecycle2, Json = "{}", SpaceId = 1 } };

    private async Task<Envelope> PostAsync(Caller caller, Credential credential, string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/" + path) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        return await SendAsync(caller, credential, request);
    }

    private Task<Envelope> GetAsync(Caller caller, Credential credential, string path) => SendAsync(caller, credential, new HttpRequestMessage(HttpMethod.Get, "/" + path));

    private async Task<Envelope> SendAsync(Caller caller, Credential credential, HttpRequestMessage request)
    {
        var login = _world.Logins[caller];

        request.Headers.Add("X-Space-Id", "1");

        if (credential == Credential.ApiKey) request.Headers.Add(ApiKeyHeader, login.ApiKey);
        else request.Headers.Authorization = new AuthenticationHeaderValue(JwtBearerDefaults.AuthenticationScheme, login.Jwt);

        var response = await _fixture.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        return new Envelope(response.StatusCode, JsonDocument.Parse(body).RootElement.GetProperty("code").GetInt32(), body);
    }

    // ── World ────────────────────────────────────────────────────────────────────────────────────

    private async Task<World> SeedAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        World world = null;

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var lifecycle = await InsertAsync(repository, unitOfWork, new Lifecycle { Name = $"lifecycle-{suffix}", Slug = $"lifecycle-{suffix}", SpaceId = 2 });
            var group = await InsertAsync(repository, unitOfWork, new ProjectGroup { Name = $"group-{suffix}", Slug = $"group-{suffix}", Description = string.Empty, SpaceId = 2 });
            var project = await InsertAsync(repository, unitOfWork, new Project { Name = $"project-{suffix}", Slug = $"project-{suffix}", ProjectGroupId = group.Id, LifecycleId = lifecycle.Id, Json = string.Empty, IncludedLibraryVariableSetIds = "[]", SpaceId = 2, LastModifiedDate = DateTimeOffset.UtcNow });
            var channel = await InsertAsync(repository, unitOfWork, new Channel { Name = "Default", Slug = "default", ProjectId = project.Id, SpaceId = 2, IsDefault = true });
            var release = await InsertAsync(repository, unitOfWork, new Release { Version = "2.0.0", ProjectId = project.Id, ChannelId = channel.Id, SpaceId = 2, LastModifiedDate = DateTimeOffset.UtcNow });
            var task = await InsertAsync(repository, unitOfWork, DeploymentTask(project.Id, 2));

            world = new World(project.Id, group.Id, lifecycle.Id, release.Id, task.Id, []);
        });

        foreach (var caller in Enum.GetValues<Caller>()) world.Logins[caller] = await CallerAsync(caller, suffix);

        return world;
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
        Caller.SpaceTwoOnly => [2],
        _ => [null]
    };

    private static ServerTask DeploymentTask(int projectId, int spaceId) => new()
    {
        Name = "Deploy", Description = "cross-space e2e task", QueueTime = DateTimeOffset.UtcNow.AddMinutes(-5), StartTime = DateTimeOffset.UtcNow.AddMinutes(-4), CompletedTime = DateTimeOffset.UtcNow,
        State = "Success", ServerNodeId = Guid.Empty, ProjectId = projectId, EnvironmentId = 0, DurationSeconds = 60, JSON = "{}", DataVersion = [], SpaceId = spaceId, LastModifiedDate = DateTimeOffset.UtcNow,
        ConcurrencyTag = string.Empty, ErrorMessage = string.Empty, BusinessProcessState = string.Empty, ServerTaskType = string.Empty, JobId = string.Empty
    };

    private static async Task<T> InsertAsync<T>(IRepository repository, IUnitOfWork unitOfWork, T entity) where T : class, Squid.Core.Persistence.Entities.IEntity
    {
        await repository.InsertAsync(entity);
        await unitOfWork.SaveChangesAsync();

        return entity;
    }
}

internal sealed record Envelope(HttpStatusCode HttpStatus, int Code, string Body)
{
    public void ShouldBeRefused(int code, string what)
    {
        Code.ShouldBe(code, customMessage: $"{what}: {Body}");
        HttpStatus.ShouldBe(HttpStatusCode.OK, customMessage: $"{what}: refusals keep travelling as the existing HTTP 200 envelope");
    }

    public void ShouldSucceed(string what) => Code.ShouldBe(200, customMessage: $"{what}: {Body}");
}
