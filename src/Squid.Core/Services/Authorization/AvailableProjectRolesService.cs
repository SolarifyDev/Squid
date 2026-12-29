using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Project;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;

namespace Squid.Core.Services.Authorization;

/// <summary>The roles the caller may give on one project, as <see cref="IRoleGivingGuard"/> decides when one is given. Says nothing about the others.</summary>
public interface IAvailableProjectRolesService : IScopedDependency
{
    Task<List<AvailableProjectRoleDto>> ListAsync(int projectId, CancellationToken ct);
}

public sealed class AvailableProjectRolesService(IProjectDataProvider projects, IUserRoleDataProvider userRoles, IRoleGivingGuard roleGiving, IResourceScopeResolverRegistry resourceScopeResolvers) : IAvailableProjectRolesService
{
    public async Task<List<AvailableProjectRoleDto>> ListAsync(int projectId, CancellationToken ct)
    {
        var project = await projects.GetProjectByIdAsync(projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("Project", projectId);
        var roles = await userRoles.GetAllAsync(ct).ConfigureAwait(false);

        var givable = (await roleGiving.GetGivableOnProjectAsync(roles, projectId, project.SpaceId, ct).ConfigureAwait(false)).Where(IsForProjects).ToList();
        var environmentIds = await ExistingEnvironmentsAsync(givable, project.SpaceId, ct).ConfigureAwait(false);

        return givable.Select(role => Describe(role, environmentIds)).Where(role => role.AllEnvironments || role.EnvironmentIds.Count > 0).OrderBy(role => role.UserRoleId).ToList();
    }

    private static bool IsForProjects(GivableRole role) => ProjectRoleService.IsForProjects(role.Role, role.Permissions.Select(permission => permission.ToString()));

    // A role may still be limited to an environment that is gone, where nothing can be given any more.
    private async Task<HashSet<int>> ExistingEnvironmentsAsync(List<GivableRole> roles, int spaceId, CancellationToken ct)
    {
        var named = roles.SelectMany(role => role.EnvironmentIds).Distinct().ToList();

        if (named.Count == 0) return [];

        return (await resourceScopeResolvers.Get(ResourceKind.Environment).LocateAsync(named, ct).ConfigureAwait(false)).Where(environment => environment.SpaceId == spaceId).Select(environment => environment.Id).ToHashSet();
    }

    private static AvailableProjectRoleDto Describe(GivableRole role, HashSet<int> existing) => new()
    {
        UserRoleId = role.Role.Id,
        Name = role.Role.Name,
        Description = role.Role.Description,
        IsBuiltIn = role.Role.IsBuiltIn,
        Permissions = role.Permissions.Select(permission => permission.ToString()).ToList(),
        AllEnvironments = role.AllEnvironments,
        EnvironmentIds = role.EnvironmentIds.Where(existing.Contains).ToList()
    };
}
