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

        var permissions = held.Select(permission => Describe(permission, target, access)).Where(permission => permission != null).ToList();

        return new MyProjectPermissionsDto { ProjectId = project.Id, Permissions = permissions };
    }

    private async Task<IReadOnlyList<PermissionGrants>> LoadHeldAsync(int spaceId, CancellationToken ct)
    {
        var all = Enum.GetValues<Permission>();

        if (currentUser.IsInternal) return all.Select(permission => new PermissionGrants(permission, [RoleScopeGrant.Unrestricted])).ToList();

        var caller = await authorization.LoadGrantsAsync(currentUser.Id ?? 0, ct).ConfigureAwait(false);

        return caller.Holds(spaceId, all);
    }

    private static MyProjectPermissionDto Describe(PermissionGrants permission, ResourceScopeTarget target, ProjectAccessLevels access)
    {
        var reaching = permission.Grants.Where(grant => ResourceScopeRules.Allows(grant, target, access)).ToList();

        if (reaching.Count == 0) return null;

        var isEverywhere = reaching.Any(grant => !ResourceScopeRules.IsEnvironmentRestricted(grant));

        return new MyProjectPermissionDto
        {
            Permission = permission.Permission.ToString(),
            EnvironmentIds = isEverywhere ? [] : reaching.SelectMany(grant => grant.EnvironmentIds).Distinct().Order().ToList(),
            ThroughRole = reaching.Any(grant => !grant.OpenProjectsOnly)
        };
    }
}
