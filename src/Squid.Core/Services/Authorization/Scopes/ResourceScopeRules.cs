using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>
/// Whether one role's scope covers one target. Projects and project groups are one dimension: a role restricted to projects and/or groups
/// covers a project that it lists or whose group it lists, and covers a project group (a target with no project) only when it lists that
/// group. Environments are the other dimension. An empty restriction leaves its dimension open, and a target not bound to a dimension is
/// not restricted by it.
/// </summary>
public static class ResourceScopeRules
{
    public static bool Allows(RoleScopeGrant grant, ResourceScopeTarget target) => AllowsProjectDimension(grant, target) && AllowsEnvironment(grant, target.EnvironmentId);

    public static bool IsProjectDimensionRestricted(RoleScopeGrant grant) => grant.ProjectIds.Count > 0 || grant.ProjectGroupIds.Count > 0;

    public static bool IsEnvironmentRestricted(RoleScopeGrant grant) => grant.EnvironmentIds.Count > 0;

    public static bool IsBound(int? id) => id is > 0;

    private static bool AllowsProjectDimension(RoleScopeGrant grant, ResourceScopeTarget target)
    {
        if (!IsProjectDimensionRestricted(grant)) return true;

        if (IsBound(target.ProjectId)) return grant.ProjectIds.Contains(target.ProjectId.Value) || ListsGroup(grant, target.ProjectGroupId);

        return !IsBound(target.ProjectGroupId) || ListsGroup(grant, target.ProjectGroupId);
    }

    private static bool ListsGroup(RoleScopeGrant grant, int? projectGroupId) => IsBound(projectGroupId) && grant.ProjectGroupIds.Contains(projectGroupId.Value);

    private static bool AllowsEnvironment(RoleScopeGrant grant, int? environmentId) => !IsEnvironmentRestricted(grant) || !IsBound(environmentId) || grant.EnvironmentIds.Contains(environmentId.Value);
}
