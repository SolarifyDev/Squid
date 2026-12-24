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

    /// <summary>What the person holds, loaded once and then asked for any space and permissions, with what every member of a space sees of its open projects.</summary>
    Task<CallerGrants> LoadGrantsAsync(int userId, CancellationToken ct = default);

    /// <summary>
    /// What the person holds through roles, loaded once and then asked for any space and permissions. What every member of a space sees of its
    /// open projects comes from no role and is left out.
    /// </summary>
    Task<CallerGrants> LoadRoleGrantsAsync(int userId, CancellationToken ct = default);

    /// <summary>
    /// Authorizes one message: loads the caller's roles and scopes once for all its permissions, evaluates them in the space the message's
    /// resources belong to (all of which must share one space), refuses a permission no role grants there, and only when every granting role
    /// of some permission is restricted (or may not reach a private project) resolves the message's targets and requires each to be covered by
    /// one role. Returns the grants so the rest of the message reuses them.
    /// </summary>
    Task<IReadOnlyList<PermissionGrants>> AuthorizeAsync(MessageAuthorizationRequest request, CancellationToken ct = default);
}

/// <summary>The scope of every role that grants each of the permissions in the space (null: at system level), in their order.</summary>
public delegate IReadOnlyList<PermissionGrants> RoleGrantsLookup(int? spaceId, IReadOnlyList<Permission> permissions);

/// <summary>What a caller holds, and whether a role held in the space (null: everywhere) meets a project that is private.</summary>
public sealed record CallerGrants(RoleGrantsLookup Holds, Func<int?, bool> HasPrivateProject);

public partial class AuthorizationService(ITeamDataProvider teamDataProvider, IScopedUserRoleDataProvider scopedUserRoleDataProvider, IUserRoleDataProvider userRoleDataProvider, IProjectAccessReader projectAccess) : IAuthorizationService
{
    public async Task<PermissionCheckResult> CheckPermissionAsync(PermissionCheckRequest request, CancellationToken ct = default)
    {
        var caller = await LoadCallerRolesAsync(request.UserId, ct).ConfigureAwait(false);
        var grants = GrantsIn(caller, [request.Permission], request.SpaceId)[0];

        if (!grants.IsGranted) return PermissionCheckResult.Denied(grants.DenialReason);

        if (request.ActsOnEveryProject && MissesAPrivateProject(caller, grants, request.SpaceId)) return PermissionCheckResult.Denied(NotEveryProjectReason);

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

    public async Task<CallerGrants> LoadGrantsAsync(int userId, CancellationToken ct = default) => GrantsOf(await LoadCallerRolesAsync(userId, ct).ConfigureAwait(false));

    public async Task<CallerGrants> LoadRoleGrantsAsync(int userId, CancellationToken ct = default) => GrantsOf(WithoutOpenProjects(await LoadCallerRolesAsync(userId, ct).ConfigureAwait(false)));

    private static CallerGrants GrantsOf(CallerRoles caller) => new((spaceId, permissions) => GrantsIn(caller, permissions, spaceId), spaceId => HasPrivateProject(caller, spaceId));

    public async Task<ResourceScope> GetResourceScopeAsync(ResourceScopeRequest request, CancellationToken ct = default)
    {
        var grants = await GetScopeGrantsAsync(request, ct).ConfigureAwait(false);

        return grants.Count == 0 ? ResourceScope.None() : FoldResourceScope(grants);
    }

    public async Task<IReadOnlyList<PermissionGrants>> AuthorizeAsync(MessageAuthorizationRequest request, CancellationToken ct = default)
    {
        var caller = await LoadCallerRolesAsync(request.UserId, ct).ConfigureAwait(false);

        if (request.ThroughRolesOnly) caller = WithoutOpenProjects(caller);

        var grants = await GrantsInResourceSpaceAsync(caller, request, ct).ConfigureAwait(false);

        EnsureGranted(grants);
        EnsureEveryProjectReached(caller, request, grants);

        await EnsureTargetsCoveredAsync(caller, request, grants, ct).ConfigureAwait(false);
        await EnsureNothingMissingAsync(caller, request, ct).ConfigureAwait(false);

        return grants;
    }

    private async Task EnsureTargetsCoveredAsync(CallerRoles caller, MessageAuthorizationRequest request, IReadOnlyList<PermissionGrants> grants, CancellationToken ct)
    {
        if (!grants.Any(ResourceScopeRules.IsRestricted)) return;

        var targets = await request.ResolveTargets(ct).ConfigureAwait(false);
        var access = await projectAccess.GetLevelsAsync(grants, targets, ct).ConfigureAwait(false);
        var hidden = ResourceScopeRules.HiddenProjects(grants, targets, access);

        // What is hidden is left out first, so the rest of the message is answered as it would be beside an id that does not exist.
        if (hidden.Count > 0) targets = await request.ResolveTargetsWithout(hidden, ct).ConfigureAwait(false);

        ResourceScopeRules.EnsureCovered(grants, targets, access, NotGrantedReason);

        if (hidden.Count > 0) throw HiddenOrMissing(caller, request);
    }

    // What a private project hides is answered as if it did not exist. So that the two cannot be told apart, what does not exist is answered here
    // too, instead of by each handler in its own words, to everybody who could meet a private project; the handlers answer the others as before.
    private static async Task EnsureNothingMissingAsync(CallerRoles caller, MessageAuthorizationRequest request, CancellationToken ct)
    {
        if (request.NamesMissing == null || !MayMeetAHiddenProject(caller, request)) return;

        if (await request.NamesMissing(ct).ConfigureAwait(false)) throw HiddenOrMissing(caller, request);
    }

    // In any space: which one a missing thing would be in is not known.
    private static bool MayMeetAHiddenProject(CallerRoles caller, MessageAuthorizationRequest request) => caller.SpacesWithPrivateProjects.Any(spaceId => GrantsIn(caller, request.Permissions, spaceId) is var grants && grants.All(g => g.IsGranted) && grants.Any(ResourceScopeRules.DependsOnProjectAccess));

    private static Exception HiddenOrMissing(CallerRoles caller, MessageAuthorizationRequest request) => RefusalAsMissing(GrantsIn(caller, request.Permissions, request.SpaceId), new PrivateProjectException());

    private static void EnsureGranted(IReadOnlyList<PermissionGrants> grants)
    {
        var denied = grants.FirstOrDefault(g => !g.IsGranted);

        if (denied != null)
            throw new PermissionDeniedException(denied.Permission, denied.DenialReason);
    }

    private static void EnsureEveryProjectReached(CallerRoles caller, MessageAuthorizationRequest request, IReadOnlyList<PermissionGrants> grants)
    {
        var limited = request.ActsOnEveryProject ? grants.FirstOrDefault(g => MissesAPrivateProject(caller, g, request.SpaceId)) : null;

        if (limited != null)
            throw new PermissionDeniedException(limited.Permission, NotEveryProjectReason);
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

    public const string NotEveryProjectReason = "This acts on every project of the space, which needs a role that reaches all of them, such as Space Owner";

    private static string NotGrantedReason(Permission permission) => $"Permission {permission} not granted to user";
}
