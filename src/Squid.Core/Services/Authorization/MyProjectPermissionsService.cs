using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Project;

namespace Squid.Core.Services.Authorization;

/// <summary>What the caller may do with one project, by the rules every request is held to, so that a page can leave out what would be refused.</summary>
public interface IMyProjectPermissionsService : IScopedDependency
{
    Task<MyProjectPermissionsDto> GetAsync(int projectId, CancellationToken ct);
}

public sealed class MyProjectPermissionsService(ICurrentUser currentUser, IAuthorizationService authorization, IProjectAccessReader projectAccess, IProjectDataProvider projects) : IMyProjectPermissionsService
{
    public async Task<MyProjectPermissionsDto> GetAsync(int projectId, CancellationToken ct)
    {
        var project = await projects.GetProjectByIdAsync(projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("Project", projectId);

        var target = new ResourceScopeTarget(project.Id, project.ProjectGroupId);
        var held = await LoadHeldAsync(project.SpaceId, ct).ConfigureAwait(false);
        var access = await projectAccess.GetLevelsAsync(held, [target], ct).ConfigureAwait(false);

        var reaching = held.Select(permission => new PermissionGrants(permission.Permission, permission.Grants.Where(grant => ResourceScopeRules.Allows(grant, target, access)).ToList())).ToList();

        return new MyProjectPermissionsDto { ProjectId = project.Id, Permissions = reaching.Where(IsGivenByARole).Select(ThroughRoles).ToList(), AsMember = reaching.Where(IsAddedByMembership).Select(permission => permission.Permission.ToString()).ToList() };
    }

    private async Task<IReadOnlyList<PermissionGrants>> LoadHeldAsync(int spaceId, CancellationToken ct)
    {
        var all = Enum.GetValues<Permission>();

        if (currentUser.IsInternal) return all.Select(permission => new PermissionGrants(permission, [RoleScopeGrant.Unrestricted])).ToList();

        var caller = await authorization.LoadGrantsAsync(currentUser.Id ?? 0, ct).ConfigureAwait(false);

        return caller.Holds(spaceId, all);
    }

    private static bool IsGivenByARole(PermissionGrants permission) => permission.Grants.Any(grant => !grant.OpenProjectsOnly);

    private static bool IsGivenEverywhere(PermissionGrants permission) => permission.Grants.Any(grant => !grant.OpenProjectsOnly && !ResourceScopeRules.IsEnvironmentRestricted(grant));

    private static bool IsAddedByMembership(PermissionGrants permission) => permission.Grants.Any(grant => grant.OpenProjectsOnly) && !IsGivenEverywhere(permission);

    private static MyProjectPermissionDto ThroughRoles(PermissionGrants permission) => new()
    {
        Permission = permission.Permission.ToString(),
        EnvironmentIds = IsGivenEverywhere(permission) ? [] : permission.Grants.SelectMany(grant => grant.EnvironmentIds).Distinct().Order().ToList()
    };
}
