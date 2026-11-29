using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Autofac;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Mediator.Net;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums;
using Squid.Message.Requests.Deployments.Deployment;
using Squid.Message.Requests.Deployments.Project;
using Xunit;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High fidelity: the production API host (Program host builder + Startup: authentication, MVC, global exception filter) on a TestServer
/// over a real, isolated Postgres database and real Redis, driving the real mediator pipeline, authorization middleware, scope resolvers and
/// list queries. A user whose only role is scoped to project "In" and environment "Staging" calls the HTTP API with an API key and with a
/// JWT: out-of-scope writes come back as the existing permission-denied envelope (HTTP 200, envelope code 403), in-scope writes are not
/// refused, and lists show only in-scope items. The internal (recurring-job) caller is not narrowed.
/// </summary>
[Trait("Category", "E2E")]
public class RoleScopeApiE2ETests : IClassFixture<ApiHostE2EFixture<RoleScopeApiE2ETests>>, IAsyncLifetime
{
    private const string ApiKeyHeader = "X-API-KEY";
    private const string Password = "123456";

    private readonly ApiHostE2EFixture<RoleScopeApiE2ETests> _fixture;

    private sealed record World(int InProject, int OutProject, int InGroup, int OutGroup, int Lifecycle, int Staging, int Production, int InRelease, string ApiKey, string Jwt);

    private static World _world;

    public RoleScopeApiE2ETests(ApiHostE2EFixture<RoleScopeApiE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public enum Credential { ApiKey, Jwt }

    public async Task InitializeAsync() => _world ??= await SeedAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.ApiKey)]
    [InlineData(Credential.Jwt)]
    public async Task DeployingToAnOutOfScopeEnvironment_IsRefused(Credential credential)
    {
        var envelope = await PostAsync(credential, "api/deployments/create", new { ReleaseId = _world.InRelease, EnvironmentId = _world.Production });

        envelope.Code.ShouldBe(403, customMessage: $"deploying the in-scope project to Production must be refused for a Staging-scoped caller: {envelope.Body}");
        envelope.HttpStatus.ShouldBe(HttpStatusCode.OK, customMessage: "denials keep travelling as the existing HTTP 200 envelope");
    }

    [Theory]
    [InlineData(Credential.ApiKey)]
    [InlineData(Credential.Jwt)]
    public async Task DeployingInScope_IsNotRefused(Credential credential)
    {
        var envelope = await PostAsync(credential, "api/deployments/create", new { ReleaseId = _world.InRelease, EnvironmentId = _world.Staging });

        envelope.Code.ShouldNotBe(403, customMessage: envelope.Body);
        envelope.Code.ShouldNotBe(401, customMessage: envelope.Body);
    }

    [Theory]
    [InlineData(Credential.ApiKey)]
    [InlineData(Credential.Jwt)]
    public async Task EditingAnOutOfScopeProject_IsRefused(Credential credential)
    {
        var envelope = await PostAsync(credential, "api/projects/update", ProjectEdit(_world.OutProject, _world.OutGroup, "Out project"));

        envelope.Code.ShouldBe(403, customMessage: $"editing a project outside the caller's project scope must be refused: {envelope.Body}");
    }

    [Theory]
    [InlineData(Credential.ApiKey)]
    [InlineData(Credential.Jwt)]
    public async Task EditingAnInScopeProject_Succeeds(Credential credential)
    {
        var envelope = await PostAsync(credential, "api/projects/update", ProjectEdit(_world.InProject, _world.InGroup, "In project"));

        envelope.Code.ShouldBe(200, customMessage: envelope.Body);
    }

    [Theory]
    [InlineData(Credential.ApiKey)]
    [InlineData(Credential.Jwt)]
    public async Task Lists_ShowOnlyInScopeItems(Credential credential)
    {
        var projects = await GetAsync(credential, "api/projects/list?pageIndex=1&pageSize=50");
        var environments = await GetAsync(credential, "api/environments/list?pageIndex=1&pageSize=50");

        Ids(projects, "projects").ShouldBe([_world.InProject]);
        projects.Data.GetProperty("count").GetInt32().ShouldBe(1);
        Ids(environments, "environments").ShouldBe([_world.Staging]);
    }

    [Fact]
    public async Task InternalCaller_IsNeitherRefusedNorNarrowed()
    {
        await using var scope = _fixture.Services.GetRequiredService<ILifetimeScope>().BeginLifetimeScope();
        var mediator = scope.Resolve<IMediator>();

        var projects = await mediator.RequestAsync<GetProjectsRequest, GetProjectsResponse>(new GetProjectsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 });
        var preview = await Record.ExceptionAsync(() => mediator.RequestAsync<GetDeploymentRequest, GetDeploymentResponse>(new GetDeploymentRequest { SpaceId = 1, Id = 987654 }));

        projects.Data.Projects.Select(p => p.Id).ShouldBe([_world.InProject, _world.OutProject], ignoreOrder: true);
        preview.ShouldNotBeOfType<PermissionDeniedException>();
    }

    // ── HTTP ─────────────────────────────────────────────────────────────────────────────────────

    private sealed record Envelope(HttpStatusCode HttpStatus, int Code, JsonElement Data, string Body);

    private async Task<Envelope> PostAsync(Credential credential, string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/" + path) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        return await SendAsync(credential, request);
    }

    private Task<Envelope> GetAsync(Credential credential, string path) => SendAsync(credential, new HttpRequestMessage(HttpMethod.Get, "/" + path));

    private async Task<Envelope> SendAsync(Credential credential, HttpRequestMessage request)
    {
        request.Headers.Add("X-Space-Id", "1");

        if (credential == Credential.ApiKey) request.Headers.Add(ApiKeyHeader, _world.ApiKey);
        else request.Headers.Authorization = new AuthenticationHeaderValue(JwtBearerDefaults.AuthenticationScheme, _world.Jwt);

        var response = await _fixture.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var root = JsonDocument.Parse(body).RootElement.Clone();

        return new Envelope(response.StatusCode, root.GetProperty("code").GetInt32(), root.TryGetProperty("data", out var data) ? data : default, body);
    }

    private static int[] Ids(Envelope envelope, string listName) => envelope.Data.GetProperty(listName).EnumerateArray().Select(item => item.GetProperty("id").GetInt32()).ToArray();

    private object ProjectEdit(int projectId, int groupId, string name) => new { Id = projectId, Project = new { Name = name, Slug = name.ToLowerInvariant().Replace(' ', '-'), ProjectGroupId = groupId, LifecycleId = _world.Lifecycle, Json = "{}", SpaceId = 1 } };

    // ── World ────────────────────────────────────────────────────────────────────────────────────

    private async Task<World> SeedAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var user = await _fixture.CreateUserAsync($"scoped-{suffix}", Password);
        var login = await _fixture.LoginAsync(user.UserAccount.UserName, Password);
        var apiKey = $"scoped-key-{suffix}";

        await _fixture.AddApiKeyAsync(user.UserAccount.Id, apiKey);

        World world = null;

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var lifecycle = await InsertAsync(repository, unitOfWork, new Lifecycle { Name = $"lifecycle-{suffix}", Slug = $"lifecycle-{suffix}", SpaceId = 1 });
            var inGroup = await InsertAsync(repository, unitOfWork, new ProjectGroup { Name = $"in-{suffix}", Slug = $"in-{suffix}", Description = string.Empty, SpaceId = 1 });
            var outGroup = await InsertAsync(repository, unitOfWork, new ProjectGroup { Name = $"out-{suffix}", Slug = $"out-{suffix}", Description = string.Empty, SpaceId = 1 });
            var staging = await InsertAsync(repository, unitOfWork, new DeploymentEnvironment { Name = $"Staging-{suffix}", Slug = $"staging-{suffix}", SpaceId = 1 });
            var production = await InsertAsync(repository, unitOfWork, new DeploymentEnvironment { Name = $"Production-{suffix}", Slug = $"production-{suffix}", SpaceId = 1 });
            var inProject = await InsertAsync(repository, unitOfWork, Project($"in-project-{suffix}", inGroup.Id, lifecycle.Id));
            var outProject = await InsertAsync(repository, unitOfWork, Project($"out-project-{suffix}", outGroup.Id, lifecycle.Id));
            var channel = await InsertAsync(repository, unitOfWork, new Channel { Name = "Default", Slug = "default", ProjectId = inProject.Id, SpaceId = 1, IsDefault = true });
            var release = await InsertAsync(repository, unitOfWork, new Release { Version = "1.0.0", ProjectId = inProject.Id, ChannelId = channel.Id, SpaceId = 1, LastModifiedDate = DateTimeOffset.UtcNow });

            world = new World(inProject.Id, outProject.Id, inGroup.Id, outGroup.Id, lifecycle.Id, staging.Id, production.Id, release.Id, apiKey, login.AccessToken);
        });

        await _fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var team = new Team { Name = $"scoped-team-{suffix}", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = user.UserAccount.Id });

            var role = new UserRole { Name = $"scoped-role-{suffix}", IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem).Select(p => p.ToString()).ToList());

            var scopedRole = new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = 1 };
            await scopedRoles.AddAsync(scopedRole);
            await scopedRoles.SetProjectScopeAsync(scopedRole.Id, [world.InProject]);
            await scopedRoles.SetEnvironmentScopeAsync(scopedRole.Id, [world.Staging]);
        });

        return world;
    }

    private static Project Project(string name, int groupId, int lifecycleId) => new() { Name = name, Slug = name, ProjectGroupId = groupId, LifecycleId = lifecycleId, Json = string.Empty, IncludedLibraryVariableSetIds = "[]", SpaceId = 1, LastModifiedDate = DateTimeOffset.UtcNow };

    private static async Task<T> InsertAsync<T>(IRepository repository, IUnitOfWork unitOfWork, T entity) where T : class, Squid.Core.Persistence.Entities.IEntity
    {
        await repository.InsertAsync(entity);
        await unitOfWork.SaveChangesAsync();

        return entity;
    }
}
