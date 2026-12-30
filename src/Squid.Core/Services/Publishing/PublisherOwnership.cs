using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Publishing;

/// <summary>Who publishes a new app owns it, so that they can look after it and let others in without anybody giving them a role first.</summary>
public interface IPublisherOwnership : IScopedDependency
{
    /// <summary>
    /// Makes the caller owner of the project they just created, in the environments they may deploy it to: publishing opens no environment to them that was closed. Belongs into the transaction that
    /// creates the project. Squid itself owns nothing.
    /// </summary>
    Task GiveAsync(int projectId, CancellationToken ct);

    /// <summary>Whether <see cref="GiveAsync"/> will make the caller owner in this environment of a project that is about to be created in the group.</summary>
    Task<bool> WillOwnAsync(int spaceId, int? projectGroupId, int environmentId, CancellationToken ct);
}

public sealed class PublisherOwnership(ICurrentUser currentUser, IAuthorizationService authorization, IProjectDataProvider projects, IProjectRoleService projectRoles) : IPublisherOwnership
{
    public async Task GiveAsync(int projectId, CancellationToken ct)
    {
        var project = await projects.GetProjectByIdAsync(projectId, ct).ConfigureAwait(false);

        if (await FindOwnerAsync(project.SpaceId, new ResourceScopeTarget(project.Id, project.ProjectGroupId), ct).ConfigureAwait(false) is not { } owner) return;

        await projectRoles.MakeOwnerAsync(project, owner.UserId, owner.EnvironmentIds, ct).ConfigureAwait(false);
    }

    public async Task<bool> WillOwnAsync(int spaceId, int? projectGroupId, int environmentId, CancellationToken ct)
    {
        // A target without a group would be covered by a role limited to other ones.
        if (!ResourceScopeRules.IsBound(projectGroupId)) return false;

        var owner = await FindOwnerAsync(spaceId, new ResourceScopeTarget(ProjectGroupId: projectGroupId), ct).ConfigureAwait(false);

        return owner != null && (owner.EnvironmentIds == null || owner.EnvironmentIds.Contains(environmentId));
    }

    /// <summary>Who owns a new project, and where; no environments means every one.</summary>
    private sealed record Owner(int UserId, List<int> EnvironmentIds);

    // The one place that says who owns what they publish. Null: nobody does.
    private async Task<Owner> FindOwnerAsync(int spaceId, ResourceScopeTarget target, CancellationToken ct)
    {
        if (currentUser.IsInternal || currentUser.Id is not { } userId) return null;

        if (!await projectRoles.CanOwnAsync(userId, ct).ConfigureAwait(false)) return null;

        var grants = await authorization.GetScopeGrantsAsync(new ResourceScopeRequest { UserId = userId, SpaceId = spaceId, Permission = Permission.DeploymentCreate }, ct).ConfigureAwait(false);
        var deploys = grants.Where(grant => ResourceScopeRules.Allows(grant, target, ProjectAccessLevels.AllFollowSpace)).ToList();

        return deploys.Count == 0 ? null : new Owner(userId, EnvironmentsOf(deploys));
    }

    // Null: every environment.
    private static List<int> EnvironmentsOf(List<RoleScopeGrant> deploys) => deploys.Any(grant => !ResourceScopeRules.IsEnvironmentRestricted(grant)) ? null : deploys.SelectMany(grant => grant.EnvironmentIds).Distinct().Order().ToList();
}
