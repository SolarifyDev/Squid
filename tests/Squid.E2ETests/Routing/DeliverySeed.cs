using Mediator.Net;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Project;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Routing;

/// <summary>A caller's two credentials: a JWT from a login and an API key of the same user.</summary>
public sealed record DeliveryCaller(string Jwt, string ApiKey);

/// <summary>A project ready to release and deploy in one space: its default channel, and a lifecycle whose one phase allows the one environment.</summary>
public sealed record DeliveryWorld(int SpaceId, int ProjectId, int ChannelId, int EnvironmentId);

/// <summary>
/// Seeds what releases, deployments and tasks hang off, as an operator would get it: the project is created by the real create-project
/// command (internal caller), so it has its deployment process, variable set and default channel. Names carry <c>name</c> only, so a fresh
/// fixture database gets the same ids and names on every run. Also creates callers holding a real built-in role in one space or at system
/// level (no space) — the level the task messages, which are not bound to a space, are authorized against — optionally restricted to projects.
/// </summary>
public static class DeliverySeed
{
    private const string Password = "123456";

    public static async Task<DeliveryWorld> CreateAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, string name, int spaceId = 1)
    {
        var lifecycle = new Lifecycle { Name = $"{name}-lifecycle", Slug = $"{name}-lifecycle", SpaceId = spaceId };
        var group = new ProjectGroup { Name = $"{name}-group", Slug = $"{name}-group", Description = string.Empty, SpaceId = spaceId };
        var environment = new DeploymentEnvironment { Name = $"{name}-environment", Slug = $"{name}-environment", SpaceId = spaceId };

        await fixture.Run<IRepository, IUnitOfWork>((repository, unitOfWork) => InsertLifecycleAsync(repository, unitOfWork, lifecycle, group, environment)).ConfigureAwait(false);

        var project = await fixture.Run<IMediator, CreateProjectResponse>(mediator => mediator.SendAsync<CreateProjectCommand, CreateProjectResponse>(new CreateProjectCommand { Project = new CreateOrUpdateProjectModel { Name = $"{name}-project", Slug = $"{name}-project", ProjectGroupId = group.Id, LifecycleId = lifecycle.Id, Json = "{}", SpaceId = spaceId } })).ConfigureAwait(false);
        var channel = await fixture.Run<IChannelDataProvider, Channel>(channels => channels.GetDefaultChannelByProjectIdAsync(project.Data.Id)).ConfigureAwait(false);

        return new DeliveryWorld(spaceId, project.Data.Id, channel.Id, environment.Id);
    }

    /// <summary>A user holding <paramref name="role"/> in <paramref name="spaceId"/> (null: at system level), optionally restricted to <paramref name="projectScope"/>.</summary>
    public static async Task<DeliveryCaller> CreateCallerAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, BuiltInRoleDefinition role, int? spaceId, params int[] projectScope)
    {
        var userName = $"delivery-e2e-{Guid.NewGuid():N}";
        var apiKey = $"delivery-e2e-key-{Guid.NewGuid():N}";
        var user = await fixture.CreateUserAsync(userName, Password).ConfigureAwait(false);

        await fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>((teams, roles, scopedRoles) => GrantAsync(teams, roles, scopedRoles, new RoleGrant(user.UserAccount.Id, role, spaceId, projectScope))).ConfigureAwait(false);
        await fixture.AddApiKeyAsync(user.UserAccount.Id, apiKey).ConfigureAwait(false);

        return new DeliveryCaller((await fixture.LoginAsync(userName, Password).ConfigureAwait(false)).AccessToken, apiKey);
    }

    private static async Task InsertLifecycleAsync(IRepository repository, IUnitOfWork unitOfWork, Lifecycle lifecycle, ProjectGroup group, DeploymentEnvironment environment)
    {
        await repository.InsertAsync(lifecycle).ConfigureAwait(false);
        await repository.InsertAsync(group).ConfigureAwait(false);
        await repository.InsertAsync(environment).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

        var phase = new LifecyclePhase { LifecycleId = lifecycle.Id, Name = $"{lifecycle.Name}-phase", SortOrder = 1 };

        await repository.InsertAsync(phase).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

        await repository.InsertAsync(new LifecyclePhaseEnvironment { PhaseId = phase.Id, EnvironmentId = environment.Id, TargetType = LifecyclePhaseEnvironmentTargetType.Optional }).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
    }

    private sealed record RoleGrant(int UserId, BuiltInRoleDefinition Role, int? SpaceId, int[] ProjectScope);

    private static async Task GrantAsync(ITeamDataProvider teams, IUserRoleDataProvider roles, IScopedUserRoleDataProvider scopedRoles, RoleGrant grant)
    {
        var team = new Team { Name = $"delivery-e2e-team-{grant.UserId}", SpaceId = grant.SpaceId ?? 1 };

        await teams.AddAsync(team).ConfigureAwait(false);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = grant.UserId }).ConfigureAwait(false);

        var role = await roles.GetByNameAsync(grant.Role.Name).ConfigureAwait(false) ?? await AddRoleAsync(roles, grant.Role).ConfigureAwait(false);
        var scopedRole = new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = grant.SpaceId };

        await scopedRoles.AddAsync(scopedRole).ConfigureAwait(false);

        if (grant.ProjectScope.Length > 0) await scopedRoles.SetProjectScopeAsync(scopedRole.Id, grant.ProjectScope.ToList()).ConfigureAwait(false);
    }

    private static async Task<UserRole> AddRoleAsync(IUserRoleDataProvider roles, BuiltInRoleDefinition definition)
    {
        var role = new UserRole { Name = definition.Name, IsBuiltIn = true };

        await roles.AddAsync(role).ConfigureAwait(false);
        await roles.SetPermissionsAsync(role.Id, definition.Permissions.Select(p => p.ToString()).ToList()).ConfigureAwait(false);

        return role;
    }
}
