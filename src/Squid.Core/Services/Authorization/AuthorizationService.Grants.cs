using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

public partial class AuthorizationService
{
    public async Task<IReadOnlyList<RoleScopeGrant>> GetScopeGrantsAsync(ResourceScopeRequest request, CancellationToken ct = default)
    {
        var teamIds = await teamDataProvider.GetTeamIdsByUserIdAsync(request.UserId, ct).ConfigureAwait(false);
        if (teamIds.Count == 0) return [];

        var scopedRoles = await scopedUserRoleDataProvider.GetByTeamIdsAsync(teamIds, ct).ConfigureAwait(false);
        if (scopedRoles.Count == 0) return [];

        var permissionsByRoleId = await BatchLoadPermissionsAsync(scopedRoles, ct).ConfigureAwait(false);

        if (HasAdministerSystem(scopedRoles, permissionsByRoleId)) return [RoleScopeGrant.Unrestricted];

        var filteredRoles = FilterBySpace(scopedRoles, request.Permission, request.SpaceId);
        var grantingRoleIds = FindGrantingRoles(filteredRoles, permissionsByRoleId, request.Permission.ToString());

        return await LoadGrantsAsync(grantingRoleIds, ct).ConfigureAwait(false);
    }

    // Every target the request acts on must be covered by one granting role; a target two roles cover only between them is not covered.
    private async Task<PermissionCheckResult> CheckTargetsAsync(List<int> grantingRoleIds, PermissionCheckRequest request, CancellationToken ct)
    {
        var targets = CollectTargets(request);

        if (targets.Count == 0) return PermissionCheckResult.Authorized();

        var grants = await LoadGrantsAsync(grantingRoleIds, ct).ConfigureAwait(false);

        return targets.All(target => grants.Any(grant => ResourceScopeRules.Allows(grant, target))) ? PermissionCheckResult.Authorized() : NotGranted(request);
    }

    private static List<ResourceScopeTarget> CollectTargets(PermissionCheckRequest request)
    {
        var targets = request.Targets.ToList();

        if (request.ProjectId.HasValue || request.EnvironmentId.HasValue || request.ProjectGroupId.HasValue)
            targets.Add(new ResourceScopeTarget(request.ProjectId, request.ProjectGroupId, request.EnvironmentId));

        return targets;
    }

    private async Task<IReadOnlyList<RoleScopeGrant>> LoadGrantsAsync(List<int> scopedUserRoleIds, CancellationToken ct)
    {
        var grants = new List<RoleScopeGrant>();

        foreach (var scopedUserRoleId in scopedUserRoleIds)
            grants.Add(await LoadGrantAsync(scopedUserRoleId, ct).ConfigureAwait(false));

        return grants;
    }

    private async Task<RoleScopeGrant> LoadGrantAsync(int scopedUserRoleId, CancellationToken ct)
    {
        var projects = await scopedUserRoleDataProvider.GetProjectScopeAsync(scopedUserRoleId, ct).ConfigureAwait(false);
        var groups = await scopedUserRoleDataProvider.GetProjectGroupScopeAsync(scopedUserRoleId, ct).ConfigureAwait(false);
        var environments = await scopedUserRoleDataProvider.GetEnvironmentScopeAsync(scopedUserRoleId, ct).ConfigureAwait(false);

        return new RoleScopeGrant(ToSet(projects), ToSet(groups), ToSet(environments));
    }

    private static HashSet<int> ToSet(List<int> ids) => ids == null ? [] : [.. ids];

    private static PermissionCheckResult NotGranted(PermissionCheckRequest request) => PermissionCheckResult.Denied($"Permission {request.Permission} not granted to user");
}
