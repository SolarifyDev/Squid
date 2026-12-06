using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

public partial class AuthorizationService
{
    private sealed record CallerRoles(List<ScopedUserRoleWithScope> Roles, Dictionary<int, List<string>> PermissionsByRoleId, string DenialReason);

    private async Task<PermissionGrants> LoadPermissionGrantsAsync(int userId, int? spaceId, Permission permission, CancellationToken ct)
    {
        var grants = await LoadGrantsAsync(userId, spaceId, [permission], ct).ConfigureAwait(false);

        return grants[0];
    }

    // One load of the caller's teams, roles WITH their scopes (a single query) and role permissions serves every permission asked for.
    private async Task<IReadOnlyList<PermissionGrants>> LoadGrantsAsync(int userId, int? spaceId, IReadOnlyList<Permission> permissions, CancellationToken ct)
    {
        var caller = await LoadCallerRolesAsync(userId, ct).ConfigureAwait(false);

        return GrantsIn(caller, permissions, spaceId);
    }

    private static IReadOnlyList<PermissionGrants> GrantsIn(CallerRoles caller, IReadOnlyList<Permission> permissions, int? spaceId)
    {
        if (caller.DenialReason != null) return permissions.Select(p => PermissionGrants.Denied(p, caller.DenialReason)).ToList();

        if (HasAdministerSystem(caller)) return permissions.Select(p => new PermissionGrants(p, [RoleScopeGrant.Unrestricted])).ToList();

        return permissions.Select(p => GrantsFor(caller, p, spaceId)).ToList();
    }

    private async Task<CallerRoles> LoadCallerRolesAsync(int userId, CancellationToken ct)
    {
        var teamIds = await teamDataProvider.GetTeamIdsByUserIdAsync(userId, ct).ConfigureAwait(false);

        if (teamIds.Count == 0) return new CallerRoles([], [], "User is not a member of any team");

        var roles = await scopedUserRoleDataProvider.GetWithScopesByTeamIdsAsync(teamIds, ct).ConfigureAwait(false);

        if (roles.Count == 0) return new CallerRoles([], [], "No roles assigned to user's teams");

        var permissionsByRoleId = await BatchLoadPermissionsAsync(roles, ct).ConfigureAwait(false);

        return new CallerRoles(roles, permissionsByRoleId, null);
    }

    private static PermissionGrants GrantsFor(CallerRoles caller, Permission permission, int? spaceId)
    {
        var inSpace = FilterBySpace(caller.Roles, permission, spaceId);

        if (inSpace.Count == 0) return PermissionGrants.Denied(permission, "No roles match the requested space context");

        var granting = inSpace.Where(r => Holds(caller, r.Role, permission.ToString())).ToList();

        if (granting.Count == 0) return PermissionGrants.Denied(permission, NotGrantedReason(permission));

        return new PermissionGrants(permission, granting.Select(r => r.Scope).ToList()) { SpaceId = granting.Any(r => r.Role.SpaceId != null) ? spaceId : null };
    }

    // Whether any role, in any space, grants the permission: a caller holding it nowhere is refused without looking at the resources.
    private static bool HoldsAnywhere(CallerRoles caller, Permission permission) => caller.DenialReason == null && caller.Roles.Any(r => IsApplicable(r.Role, permission) && Holds(caller, r.Role, permission.ToString()));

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
