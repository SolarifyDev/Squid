using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

public partial class AuthorizationService
{
    private sealed record CallerRoles(List<ScopedUserRoleWithScope> Roles, Dictionary<int, List<string>> PermissionsByRoleId, string DenialReason)
    {
        public IReadOnlySet<int> SpacesWithPrivateProjects { get; init; } = new HashSet<int>();

        /// <summary>The spaces the caller is a member of that hold a project open to their members.</summary>
        public IReadOnlySet<int> SpacesWithOpenProjects { get; init; } = new HashSet<int>();
    }

    /// <summary>What "every member can see it" means for an open project: the app, its versions and where they run. What tells more with one of these permissions says so with <see cref="Message.Attributes.RequiresPermissionAttribute.ThroughRoleOnly"/>.</summary>
    public static readonly IReadOnlyList<Permission> OpenProjectPermissions = [Permission.ProjectView, Permission.ReleaseView, Permission.DeploymentView];

    private async Task<PermissionGrants> LoadPermissionGrantsAsync(int userId, int? spaceId, Permission permission, CancellationToken ct)
    {
        var grants = await LoadGrantsAsync(userId, spaceId, [permission], ct).ConfigureAwait(false);

        return grants[0];
    }

    // One load of the caller's teams, their own and their teams' roles WITH their scopes (a single query) and role permissions serves every permission asked for.
    private async Task<IReadOnlyList<PermissionGrants>> LoadGrantsAsync(int userId, int? spaceId, IReadOnlyList<Permission> permissions, CancellationToken ct)
    {
        var caller = await LoadCallerRolesAsync(userId, ct).ConfigureAwait(false);

        return GrantsIn(caller, permissions, spaceId);
    }

    private static IReadOnlyList<PermissionGrants> GrantsIn(CallerRoles caller, IReadOnlyList<Permission> permissions, int? spaceId)
    {
        if (HasAdministerSystem(caller)) return permissions.Select(p => new PermissionGrants(p, [RoleScopeGrant.Unrestricted])).ToList();

        return permissions.Select(p => GrantsFor(caller, p, spaceId)).ToList();
    }

    private async Task<CallerRoles> LoadCallerRolesAsync(int userId, CancellationToken ct)
    {
        var teamIds = await teamDataProvider.GetTeamIdsByUserIdAsync(userId, ct).ConfigureAwait(false);

        var roles = await scopedUserRoleDataProvider.GetWithScopesByHolderAsync(userId, teamIds, ct).ConfigureAwait(false);

        if (teamIds.Count == 0 && roles.Count == 0) return new CallerRoles([], [], "User is not a member of any team");

        var permissionsByRoleId = await BatchLoadPermissionsAsync(roles, ct).ConfigureAwait(false);

        var caller = new CallerRoles(roles, permissionsByRoleId, roles.Count == 0 ? "No roles assigned to user's teams" : null);

        return HasAdministerSystem(caller) ? caller : await WithProjectAccessAsync(caller, teamIds, ct).ConfigureAwait(false);
    }

    private async Task<CallerRoles> WithProjectAccessAsync(CallerRoles caller, List<int> teamIds, CancellationToken ct)
    {
        var inUse = await projectAccess.GetInUseAsync(teamIds, ct).ConfigureAwait(false);

        return caller with { SpacesWithPrivateProjects = inUse.SpacesWithPrivateProjects, SpacesWithOpenProjects = inUse.SpacesWithOpenProjects.Where(spaceId => IsMember(caller, inUse.SpacesOfTeams, spaceId)).ToHashSet() };
    }

    private static CallerRoles WithoutOpenProjects(CallerRoles caller) => caller with { SpacesWithOpenProjects = new HashSet<int>() };

    // A member belongs to a team of the space, or holds a role in that space through a team or on the space itself. Someone only given single projects is a
    // guest, and a role held everywhere makes no one a member of each space: the shared agent account holds one.
    private static bool IsMember(CallerRoles caller, IReadOnlySet<int> teamSpaceIds, int spaceId) => teamSpaceIds.Contains(spaceId) || caller.Roles.Any(r => r.Role.SpaceId == spaceId && (r.Role.TeamId != null || !ResourceScopeRules.IsProjectDimensionRestricted(r.Scope)));

    private static PermissionGrants GrantsFor(CallerRoles caller, Permission permission, int? spaceId)
    {
        var inSpace = FilterBySpace(caller.Roles, permission, spaceId);
        var granting = inSpace.Where(r => Holds(caller, r.Role, permission.ToString())).ToList();
        var scopes = granting.Select(r => ScopeOf(caller, r)).ToList();
        var seesOpenProjects = SeesOpenProjects(caller, permission, spaceId) && !scopes.Any(ResourceScopeRules.IsUnscoped);

        if (seesOpenProjects) scopes.Add(RoleScopeGrant.OpenProjects);

        if (scopes.Count == 0) return PermissionGrants.Denied(permission, caller.DenialReason ?? (inSpace.Count == 0 ? "No roles match the requested space context" : NotGrantedReason(permission)));

        return new PermissionGrants(permission, scopes) { SpaceId = seesOpenProjects || granting.Any(r => r.Role.SpaceId != null) ? spaceId : null };
    }

    private static RoleScopeGrant ScopeOf(CallerRoles caller, ScopedUserRoleWithScope role) => MeetsPrivateProjects(caller, role.Role) ? role.EffectiveScope : role.EffectiveScope with { CoversPrivateProjects = true };

    // Only in the space the role is held in: a private project elsewhere neither limits nor slows it. A role held everywhere meets those of every space.
    private static bool MeetsPrivateProjects(CallerRoles caller, ScopedUserRole role) => role.SpaceId is { } spaceId ? caller.SpacesWithPrivateProjects.Contains(spaceId) : caller.SpacesWithPrivateProjects.Count > 0;

    // What acts on the space as a whole and names no project. A role limited to chosen projects or groups may do so, as before, until the space holds a private project.
    private static bool MissesAPrivateProject(CallerRoles caller, PermissionGrants permission, int? spaceId) => spaceId is { } id && caller.SpacesWithPrivateProjects.Contains(id) && !permission.Grants.Any(grant => grant.CoversPrivateProjects);

    private static bool SeesOpenProjects(CallerRoles caller, Permission permission, int? spaceId) => spaceId is { } id && caller.SpacesWithOpenProjects.Contains(id) && OpenProjectPermissions.Contains(permission);

    // Whether any role, in any space, grants the permission: a caller holding it nowhere is refused without looking at the resources.
    private static bool HoldsAnywhere(CallerRoles caller, Permission permission) => HoldsThroughARole(caller, permission) || (caller.SpacesWithOpenProjects.Count > 0 && OpenProjectPermissions.Contains(permission));

    private static bool HoldsThroughARole(CallerRoles caller, Permission permission) => caller.Roles.Any(r => IsApplicable(r.Role, permission) && Holds(caller, r.Role, permission.ToString()));

    private static bool HasAdministerSystem(CallerRoles caller) => caller.Roles.Any(r => r.Role.SpaceId == null && Holds(caller, r.Role, nameof(Permission.AdministerSystem)));

    private static bool Holds(CallerRoles caller, ScopedUserRole role, string permissionName) => caller.PermissionsByRoleId.TryGetValue(role.UserRoleId, out var permissions) && permissions.Contains(permissionName);

    private static List<ScopedUserRoleWithScope> FilterBySpace(List<ScopedUserRoleWithScope> roles, Permission permission, int? spaceId)
    {
        if (IsSystemOnly(permission))
            return roles.Where(r => r.Role.SpaceId == null).ToList();

        return roles.Where(r => r.Role.SpaceId == null || r.Role.SpaceId == spaceId).ToList();
    }

    private static bool IsApplicable(ScopedUserRole role, Permission permission) => !IsSystemOnly(permission) || role.SpaceId == null;

    private static bool IsSystemOnly(Permission permission) => permission.CanApplyAtSystemLevel() && !permission.CanApplyAtSpaceLevel();

    private async Task<Dictionary<int, List<string>>> BatchLoadPermissionsAsync(List<ScopedUserRoleWithScope> roles, CancellationToken ct)
    {
        var result = new Dictionary<int, List<string>>();

        foreach (var roleId in roles.Select(r => r.Role.UserRoleId).Distinct())
            result[roleId] = await userRoleDataProvider.GetPermissionsAsync(roleId, ct).ConfigureAwait(false);

        return result;
    }
}
