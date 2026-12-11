using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Teams;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

public interface IAuthorizationService : IScopedDependency
{
    Task<PermissionCheckResult> CheckPermissionAsync(PermissionCheckRequest request, CancellationToken ct = default);
    Task EnsurePermissionAsync(PermissionCheckRequest request, CancellationToken ct = default);
    Task<ResourceScope> GetResourceScopeAsync(ResourceScopeRequest request, CancellationToken ct = default);

    /// <summary>
    /// The scope of every role that grants the permission in the space, one entry per role: <see cref="RoleScopeGrant.Unrestricted"/> alone
    /// for a system administrator, empty when no role grants it.
    /// </summary>
    Task<IReadOnlyList<RoleScopeGrant>> GetScopeGrantsAsync(ResourceScopeRequest request, CancellationToken ct = default);

    /// <summary>
    /// Authorizes one message: loads the caller's roles and scopes once for all its permissions, evaluates them in the space the message's
    /// resources belong to (all of which must share one space), refuses a permission no role grants there, and only when every granting role
    /// of some permission is restricted resolves the message's targets and requires each to be covered by one role. Returns the grants so the
    /// rest of the message reuses them.
    /// </summary>
    Task<IReadOnlyList<PermissionGrants>> AuthorizeAsync(MessageAuthorizationRequest request, CancellationToken ct = default);

    /// <summary>Returns true when the caller holds the permission in any space or at system level.</summary>
    Task<bool> HoldsPermissionAnywhereAsync(int userId, Permission permission, CancellationToken ct = default) => Task.FromResult(false);
}

public partial class AuthorizationService(ITeamDataProvider teamDataProvider, IScopedUserRoleDataProvider scopedUserRoleDataProvider, IUserRoleDataProvider userRoleDataProvider) : IAuthorizationService
{
    public async Task<PermissionCheckResult> CheckPermissionAsync(PermissionCheckRequest request, CancellationToken ct = default)
    {
        var grants = await LoadPermissionGrantsAsync(request.UserId, request.SpaceId, request.Permission, ct).ConfigureAwait(false);

        if (!grants.IsGranted) return PermissionCheckResult.Denied(grants.DenialReason);

        return ResourceScopeRules.Covers(grants.Grants, CollectTargets(request)) ? PermissionCheckResult.Authorized() : PermissionCheckResult.Denied(NotGrantedReason(request.Permission));
    }

    public async Task EnsurePermissionAsync(PermissionCheckRequest request, CancellationToken ct = default)
    {
        var result = await CheckPermissionAsync(request, ct).ConfigureAwait(false);

        if (!result.IsAuthorized)
            throw new PermissionDeniedException(request.Permission, result.Reason);
    }

    public async Task<IReadOnlyList<RoleScopeGrant>> GetScopeGrantsAsync(ResourceScopeRequest request, CancellationToken ct = default)
    {
        var grants = await LoadPermissionGrantsAsync(request.UserId, request.SpaceId, request.Permission, ct).ConfigureAwait(false);

        return grants.Grants;
    }

    public async Task<ResourceScope> GetResourceScopeAsync(ResourceScopeRequest request, CancellationToken ct = default)
    {
        var grants = await GetScopeGrantsAsync(request, ct).ConfigureAwait(false);

        return grants.Count == 0 ? ResourceScope.None() : FoldResourceScope(grants);
    }

    public async Task<IReadOnlyList<PermissionGrants>> AuthorizeAsync(MessageAuthorizationRequest request, CancellationToken ct = default)
    {
        var caller = await LoadCallerRolesAsync(request.UserId, ct).ConfigureAwait(false);

        var grants = await GrantsInResourceSpaceAsync(caller, request, ct).ConfigureAwait(false);

        EnsureGranted(grants);

        if (!grants.Any(ResourceScopeRules.IsRestricted)) return grants;

        var targets = await request.ResolveTargets(ct).ConfigureAwait(false);

        EnsureCovered(grants, targets);

        return grants;
    }

    public async Task<bool> HoldsPermissionAnywhereAsync(int userId, Permission permission, CancellationToken ct = default)
    {
        var caller = await LoadCallerRolesAsync(userId, ct).ConfigureAwait(false);

        return HasAdministerSystem(caller) || HoldsAnywhere(caller, permission);
    }

    private static void EnsureGranted(IReadOnlyList<PermissionGrants> grants)
    {
        var denied = grants.FirstOrDefault(g => !g.IsGranted);

        if (denied != null)
            throw new PermissionDeniedException(denied.Permission, denied.DenialReason);
    }

    private static void EnsureCovered(IReadOnlyList<PermissionGrants> grants, IReadOnlyList<ResourceScopeTarget> targets)
    {
        var uncovered = grants.FirstOrDefault(g => !ResourceScopeRules.Covers(g.Grants, targets));

        if (uncovered != null)
            throw new PermissionDeniedException(uncovered.Permission, NotGrantedReason(uncovered.Permission));
    }

    private static List<ResourceScopeTarget> CollectTargets(PermissionCheckRequest request)
    {
        var targets = request.Targets.ToList();

        if (request.ProjectId.HasValue || request.EnvironmentId.HasValue || request.ProjectGroupId.HasValue)
            targets.Add(new ResourceScopeTarget(request.ProjectId, request.ProjectGroupId, request.EnvironmentId));

        return targets;
    }

    // Per dimension: open when any granting role leaves it open, otherwise the union of what the roles list.
    private static ResourceScope FoldResourceScope(IReadOnlyList<RoleScopeGrant> grants)
    {
        var isProjectUnrestricted = grants.Any(g => g.ProjectIds.Count == 0);
        var isEnvironmentUnrestricted = grants.Any(g => g.EnvironmentIds.Count == 0);
        var isProjectGroupUnrestricted = grants.Any(g => g.ProjectGroupIds.Count == 0);

        if (isProjectUnrestricted && isEnvironmentUnrestricted && isProjectGroupUnrestricted) return ResourceScope.Unrestricted();

        return new ResourceScope
        {
            IsUnrestricted = false,
            IsProjectUnrestricted = isProjectUnrestricted,
            IsEnvironmentUnrestricted = isEnvironmentUnrestricted,
            IsProjectGroupUnrestricted = isProjectGroupUnrestricted,
            ProjectIds = isProjectUnrestricted ? new HashSet<int>() : grants.SelectMany(g => g.ProjectIds).ToHashSet(),
            EnvironmentIds = isEnvironmentUnrestricted ? new HashSet<int>() : grants.SelectMany(g => g.EnvironmentIds).ToHashSet(),
            ProjectGroupIds = isProjectGroupUnrestricted ? new HashSet<int>() : grants.SelectMany(g => g.ProjectGroupIds).ToHashSet(),
        };
    }

    private static string NotGrantedReason(Permission permission) => $"Permission {permission} not granted to user";
}
