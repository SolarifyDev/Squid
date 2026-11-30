using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.Message.Commands.Publishing;
using Squid.Message.Enums;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>
/// Publishing through the REAL mediator pipeline by a caller whose role is scoped. The project publishing reuses (found by its package
/// marker) and the default project group a new project goes into are only known mid-flow; both are checked against the caller's scope
/// before the first write, so a refused publish leaves no project, release or variable behind. Scopes: "unrestricted", "project:in"
/// (the package's project), "project:other", "group:apps" (the space's default group), "group:other", "env:prod", "env:other".
/// </summary>
public partial class PublishPackageIntegrationTests
{
    private sealed record ScopeWorld(Space Space, int OtherProjectId, int OtherGroupId, int AppsGroupId, int OtherEnvironmentId);

    private sealed record Rows(int Projects, int Releases, int VariableSets, int Variables);

    [Theory]
    [InlineData("unrestricted", true)]
    [InlineData("group:apps", true)]
    [InlineData("env:prod", true)]
    [InlineData("group:other", false)]
    [InlineData("project:other", false)]
    [InlineData("env:other", false)]
    public async Task FirstPublish_ByAScopedCaller_IsAllowedOnlyIntoTheirScope_AndARefusalWritesNothing(string scope, bool allowed)
    {
        var world = await SetUpScopedAsync();
        await PushAsync(world.Space.SpaceId, StaticSite(), "1.0.0");
        var before = await RowsAsync();

        var outcome = await Record.ExceptionAsync(() => PublishAsAsync(world, scope, "1.0.0"));

        AssertOutcome(outcome, allowed, scope);
        if (!allowed) (await RowsAsync()).ShouldBe(before, $"a publish refused for {scope} must leave nothing behind");
    }

    [Theory]
    [InlineData("unrestricted", true)]
    [InlineData("project:in", true)]
    [InlineData("group:apps", true)]
    [InlineData("project:other", false)]
    [InlineData("group:other", false)]
    [InlineData("env:other", false)]
    public async Task RepublishingTheExistingProject_ByAScopedCaller_IsAllowedOnlyWhenItIsInScope_AndARefusalWritesNothing(string scope, bool allowed)
    {
        var world = await SetUpScopedAsync();
        await PushAsync(world.Space.SpaceId, StaticSite("one"), "1.0.0");
        await PushAsync(world.Space.SpaceId, StaticSite("two"), "1.0.1");
        await PublishAsync(world.Space, "1.0.0");
        var before = await RowsAsync();

        var outcome = await Record.ExceptionAsync(() => PublishAsAsync(world, scope, "1.0.1"));

        AssertOutcome(outcome, allowed, scope);
        if (!allowed) (await RowsAsync()).ShouldBe(before, $"a publish refused for {scope} must leave nothing behind");
        if (allowed) (await RowsAsync()).Releases.ShouldBe(before.Releases + 1);
    }

    private static void AssertOutcome(Exception outcome, bool allowed, string scope)
    {
        if (allowed) outcome.ShouldBeNull($"{scope} should be allowed to publish: {outcome}");
        else outcome.ShouldBeOfType<PermissionDeniedException>($"{scope} must be refused");
    }

    private async Task PublishAsAsync(ScopeWorld world, string scope, string version)
    {
        var userId = await GrantPublisherAsync(world, scope);
        var command = new PublishPackageCommand { SpaceId = world.Space.SpaceId, PackageId = PackageId, Version = version, EnvironmentId = world.Space.EnvironmentId, TargetRoles = [Role], Inputs = new() { ["hostPort"] = "8080" } };

        await Run<IMediator>(mediator => mediator.SendAsync<PublishPackageCommand, PublishPackageResponse>(command), b => b.RegisterInstance<ICurrentUser>(new Publisher(userId)).SingleInstance());
    }

    private async Task<ScopeWorld> SetUpScopedAsync()
    {
        var space = await SetUpAsync();
        ScopeWorld world = null;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var apps = await repository.QueryNoTracking<ProjectGroup>(g => g.SpaceId == space.SpaceId).SingleAsync();
            var otherGroup = new ProjectGroup { Name = "Other", Slug = "other", Description = "Other", SpaceId = space.SpaceId };
            var otherEnvironment = new Environment { Name = "Other", Slug = "other", SpaceId = space.SpaceId, SortOrder = 5 };

            await repository.InsertAsync(otherGroup);
            await repository.InsertAsync(otherEnvironment);
            await unitOfWork.SaveChangesAsync();

            var otherProject = new Project { Name = "Other project", Slug = "other-project", ProjectGroupId = otherGroup.Id, LifecycleId = 0, Json = "{}", IncludedLibraryVariableSetIds = "[]", SpaceId = space.SpaceId, LastModifiedDate = DateTimeOffset.UtcNow };

            await repository.InsertAsync(otherProject);
            await unitOfWork.SaveChangesAsync();

            world = new ScopeWorld(space, otherProject.Id, otherGroup.Id, apps.Id, otherEnvironment.Id);
        });

        return world;
    }

    private async Task<int> GrantPublisherAsync(ScopeWorld world, string scope)
    {
        var userId = 9000 + Math.Abs(scope.GetHashCode() % 900);
        var projectInScope = scope == "project:in" ? await PublishedProjectIdAsync(world) : 0;

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var team = new Team { Name = $"publisher-{scope}", SpaceId = world.Space.SpaceId };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });

            var role = new UserRole { Name = $"publisher-{scope}", IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem).Select(p => p.ToString()).ToList());

            var scoped = new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = world.Space.SpaceId };
            await scopedRoles.AddAsync(scoped);
            await ApplyScopeAsync(scopedRoles, scoped.Id, scope, world, projectInScope);
        });

        return userId;
    }

    private static Task ApplyScopeAsync(IScopedUserRoleDataProvider scopedRoles, int scopedRoleId, string scope, ScopeWorld world, int projectInScope) => scope switch
    {
        "project:in" => scopedRoles.SetProjectScopeAsync(scopedRoleId, [projectInScope]),
        "project:other" => scopedRoles.SetProjectScopeAsync(scopedRoleId, [world.OtherProjectId]),
        "group:apps" => scopedRoles.SetProjectGroupScopeAsync(scopedRoleId, [world.AppsGroupId]),
        "group:other" => scopedRoles.SetProjectGroupScopeAsync(scopedRoleId, [world.OtherGroupId]),
        "env:prod" => scopedRoles.SetEnvironmentScopeAsync(scopedRoleId, [world.Space.EnvironmentId]),
        "env:other" => scopedRoles.SetEnvironmentScopeAsync(scopedRoleId, [world.OtherEnvironmentId]),
        _ => Task.CompletedTask
    };

    private Task<int> PublishedProjectIdAsync(ScopeWorld world) => QueryAsync(r => r.QueryNoTracking<Project>(p => p.SpaceId == world.Space.SpaceId && p.Id != world.OtherProjectId).Select(p => p.Id).SingleAsync());

    private async Task<Rows> RowsAsync() => new(await CountAsync<Project>(), await CountAsync<ReleaseEntity>(), await CountAsync<VariableSet>(), await CountAsync<Variable>());

    private sealed class Publisher(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"publisher-{id}";
        public bool IsInternal => false;
    }
}
