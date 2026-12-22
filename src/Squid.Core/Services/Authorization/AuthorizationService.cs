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
    /// of some permission is restricted (or may not reach a private project) resolves the message's targets and requires each to be covered by
    /// one role. Returns the grants so the rest of the message reuses them.
    /// </summary>
    Task<IReadOnlyList<PermissionGrants>> AuthorizeAsync(MessageAuthorizationRequest request, CancellationToken ct = default);
}

public partial class AuthorizationService(ITeamDataProvider teamDataProvider, IScopedUserRoleDataProvider scopedUserRoleDataProvider, IUserRoleDataProvider userRoleDataProvider, IProjectAccessReader projectAccess) : IAuthorizationService
{
    public async Task<PermissionCheckResult> CheckPermissionAsync(PermissionCheckRequest request, CancellationToken ct = default)
    {
        var grants = await LoadPermissionGrantsAsync(request.UserId, request.SpaceId, request.Permission, ct).ConfigureAwait(false);

        if (!grants.IsGranted) return PermissionCheckResult.Denied(grants.DenialReason);

        var targets = CollectTargets(request);
        var access = await projectAccess.GetLevelsAsync([grants], targets, ct).ConfigureAwait(false);

        return ResourceScopeRules.Covers(grants.Grants, targets, access) ? PermissionCheckResult.Authorized() : PermissionCheckResult.Denied(NotGrantedReason(request.Permission));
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

        if (request.ThroughRolesOnly) caller = caller with { SpacesWithOpenProjects = new HashSet<int>() };

        var grants = await GrantsInResourceSpaceAsync(caller, request, ct).ConfigureAwait(false);

        EnsureGranted(grants);

        if (!grants.Any(ResourceScopeRules.IsRestricted)) return grants;

        var targets = await request.ResolveTargets(ct).ConfigureAwait(false);

        var access = await projectAccess.GetLevelsAsync(grants, targets, ct).ConfigureAwait(false);

        ResourceScopeRules.EnsureCovered(grants, targets, access, NotGrantedReason, () => HiddenOrMissing(caller, request));

        await EnsureNothingMissingAsync(caller, request, ct).ConfigureAwait(false);

        return grants;
    }

    // A private project is answered as one that does not exist. So that the two cannot be told apart, what does not exist is answered here
    // too, instead of by each handler in its own words; without a private project the handlers answer as before.
    private static async Task EnsureNothingMissingAsync(CallerRoles caller, MessageAuthorizationRequest request, CancellationToken ct)
    {
        if (!caller.PrivateProjectsExist || request.NamesMissing == null) return;

        if (await request.NamesMissing(ct).ConfigureAwait(false)) throw HiddenOrMissing(caller, request);
    }

    private static Exception HiddenOrMissing(CallerRoles caller, MessageAuthorizationRequest request) => RefusalAsMissing(GrantsIn(caller, request.Permissions, request.SpaceId), new PrivateProjectException());

    private static void EnsureGranted(IReadOnlyList<PermissionGrants> grants)
    {
        var denied = grants.FirstOrDefault(g => !g.IsGranted);

        if (denied != null)
            throw new PermissionDeniedException(denied.Permission, denied.DenialReason);
    }

    private static List<ResourceScopeTarget> CollectTargets(PermissionCheckRequest request)
    {
        var targets = request.Targets.ToList();

        if (request.ProjectId.HasValue || request.EnvironmentId.HasValue || request.ProjectGroupId.HasValue)
            targets.Add(new ResourceScopeTarget(request.ProjectId, request.ProjectGroupId, request.EnvironmentId));

        return targets;
    }

    // Per dimension: open when any granting role leaves it open, otherwise the union of what the roles list. Says nothing about private or open projects.
    private static ResourceScope FoldResourceScope(IReadOnlyList<RoleScopeGrant> grants)
    {
        var isProjectUnrestricted = grants.Any(g => IsOpen(g, g.ProjectIds));
        var isEnvironmentUnrestricted = grants.Any(g => g.EnvironmentIds.Count == 0 && !g.OpenProjectsOnly);
        var isProjectGroupUnrestricted = grants.Any(g => IsOpen(g, g.ProjectGroupIds));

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

    private static bool IsOpen(RoleScopeGrant grant, IReadOnlySet<int> listed) => listed.Count == 0 && !grant.LimitedToProjects && !grant.OpenProjectsOnly;

    private static string NotGrantedReason(Permission permission) => $"Permission {permission} not granted to user";
}
