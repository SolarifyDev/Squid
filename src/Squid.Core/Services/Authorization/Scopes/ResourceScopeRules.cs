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

    /// <summary>Every target is covered by ONE of the granting roles; a target two roles cover only between them is not covered.</summary>
    public static bool Covers(IReadOnlyList<RoleScopeGrant> grants, IReadOnlyCollection<ResourceScopeTarget> targets) => targets.All(target => grants.Any(grant => Allows(grant, target)));

    /// <summary>True when no granting role leaves every dimension open, so the resources a message acts on decide the outcome.</summary>
    public static bool IsRestricted(PermissionGrants permission) => !permission.Grants.Any(IsUnrestricted);

    public static bool IsUnrestricted(RoleScopeGrant grant) => !IsProjectDimensionRestricted(grant) && !IsEnvironmentRestricted(grant);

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
