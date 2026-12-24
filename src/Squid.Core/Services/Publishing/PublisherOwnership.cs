using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Publishing;

/// <summary>Who publishes a new app owns it, so that they can look after it and let others in without anybody giving them a role first.</summary>
public interface IPublisherOwnership : IScopedDependency
{
    /// <summary>
    /// Makes the caller owner of the project they just created, in the environments they may deploy it to: publishing opens no environment to them that was closed. Belongs into the transaction that
    /// creates the project. Squid itself owns nothing.
    /// </summary>
    Task GiveAsync(int projectId, CancellationToken ct);
}

public sealed class PublisherOwnership(ICurrentUser currentUser, IAuthorizationService authorization, IProjectDataProvider projects, IProjectRoleService projectRoles) : IPublisherOwnership
{
    public async Task GiveAsync(int projectId, CancellationToken ct)
    {
        if (currentUser.IsInternal || currentUser.Id is not { } userId) return;

        var project = await projects.GetProjectByIdAsync(projectId, ct).ConfigureAwait(false);
        var deploys = await DeployGrantsAsync(project, userId, ct).ConfigureAwait(false);

        if (deploys.Count == 0) return;

        await projectRoles.MakeOwnerAsync(project, userId, EnvironmentsOf(deploys), ct).ConfigureAwait(false);
    }

    private async Task<List<RoleScopeGrant>> DeployGrantsAsync(ProjectEntity project, int userId, CancellationToken ct)
    {
        var grants = await authorization.GetScopeGrantsAsync(new ResourceScopeRequest { UserId = userId, SpaceId = project.SpaceId, Permission = Permission.DeploymentCreate }, ct).ConfigureAwait(false);

        return grants.Where(grant => ResourceScopeRules.Allows(grant, new ResourceScopeTarget(project.Id, project.ProjectGroupId), ProjectAccessLevels.AllFollowSpace)).ToList();
    }

    // Null: every environment.
    private static List<int> EnvironmentsOf(List<RoleScopeGrant> deploys) => deploys.Any(grant => !ResourceScopeRules.IsEnvironmentRestricted(grant)) ? null : deploys.SelectMany(grant => grant.EnvironmentIds).Distinct().Order().ToList();
}
