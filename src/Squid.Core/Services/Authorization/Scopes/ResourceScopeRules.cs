using Squid.Core.Services.Authorization.Exceptions;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>
/// Whether one role's scope covers one target. Projects and project groups are one dimension: a role restricted to projects and/or groups
/// covers a project that it lists or whose group it lists, and covers a project group (a target with no project) only when it lists that
/// group. Environments are the other dimension. An empty restriction leaves its dimension open, and a target not bound to a dimension is
/// not restricted by it. A private project is covered only by a role that lists it, or by a space owner's.
/// </summary>
public static class ResourceScopeRules
{
    public static bool Allows(RoleScopeGrant grant, ResourceScopeTarget target, ProjectAccessLevels access)
    {
        if (grant.OpenProjectsOnly) return IsBound(target.ProjectId) ? access.Of(target.ProjectId) == ProjectAccess.Open : IsGroupOnly(target) && access.GroupsWithAnOpenProject.Contains(target.ProjectGroupId.Value);

        return !IsHiddenAsPrivate(grant, target.ProjectId, access) && AllowsProjectDimension(grant, target) && AllowsEnvironment(grant, target.EnvironmentId);
    }

    /// <summary>Like <see cref="Allows"/> for something as wide as a role: what the target leaves open means every project or every environment, so only a role that leaves it open too covers it.</summary>
    public static bool AllowsAll(RoleScopeGrant grant, ResourceScopeTarget target, ProjectAccessLevels access)
    {
        if (!IsBound(target.ProjectId) && !IsBound(target.ProjectGroupId) && IsProjectDimensionRestricted(grant)) return false;
        if (!IsBound(target.EnvironmentId) && IsEnvironmentRestricted(grant)) return false;

        return Allows(grant, target, access);
    }

    /// <summary>Every target is covered by ONE of the granting roles; a target two roles cover only between them is not covered.</summary>
    public static bool Covers(IReadOnlyList<RoleScopeGrant> grants, IReadOnlyCollection<ResourceScopeTarget> targets, ProjectAccessLevels access) => targets.All(target => grants.Any(grant => Allows(grant, target, access)));

    /// <summary>
    /// The private projects among the targets that the roles behind some permission do not reach at all. To the caller they do not exist, and neither does anything in them. A project they do reach,
    /// though not in the environment asked about, is refused like any other.
    /// </summary>
    public static IReadOnlySet<int> HiddenProjects(IReadOnlyList<PermissionGrants> grants, IReadOnlyCollection<ResourceScopeTarget> targets, ProjectAccessLevels access)
    {
        var projects = targets.Where(target => access.Of(target.ProjectId) == ProjectAccess.Private).Select(target => target with { EnvironmentId = null }).Distinct();

        return projects.Where(project => grants.Any(permission => !Covers(permission.Grants, [project], access))).Select(project => project.ProjectId.Value).ToHashSet();
    }

    /// <summary>Refuses the first permission whose roles do not cover every target.</summary>
    public static void EnsureCovered(IReadOnlyList<PermissionGrants> grants, IReadOnlyCollection<ResourceScopeTarget> targets, ProjectAccessLevels access, Func<Permission, string> reason)
    {
        var uncovered = grants.FirstOrDefault(permission => !Covers(permission.Grants, targets, access));

        if (uncovered == null) return;

        throw new PermissionDeniedException(uncovered.Permission, reason(uncovered.Permission));
    }

    /// <summary>True when no granting role leaves every dimension open, so the resources a message acts on decide the outcome.</summary>
    public static bool IsRestricted(PermissionGrants permission) => !permission.Grants.Any(IsUnrestricted);

    public static bool IsUnrestricted(RoleScopeGrant grant) => grant.CoversPrivateProjects && IsUnscoped(grant);

    /// <summary>Open in every dimension, though private projects may still be out of its reach.</summary>
    public static bool IsUnscoped(RoleScopeGrant grant) => !grant.OpenProjectsOnly && !IsProjectDimensionRestricted(grant) && !IsEnvironmentRestricted(grant);

    /// <summary>Whether the access setting of a project can change what the permission covers.</summary>
    public static bool DependsOnProjectAccess(PermissionGrants permission) => permission.Grants.Any(grant => grant.OpenProjectsOnly || !grant.CoversPrivateProjects);

    public static bool IsProjectDimensionRestricted(RoleScopeGrant grant) => grant.LimitedToProjects || grant.ProjectIds.Count > 0 || grant.ProjectGroupIds.Count > 0;

    public static bool IsEnvironmentRestricted(RoleScopeGrant grant) => grant.EnvironmentIds.Count > 0;

    /// <summary>A project group itself, not a project in it.</summary>
    public static bool IsGroupOnly(ResourceScopeTarget target) => !IsBound(target.ProjectId) && IsBound(target.ProjectGroupId);

    public static bool IsBound(int? id) => id is > 0;

    private static bool IsHiddenAsPrivate(RoleScopeGrant grant, int? projectId, ProjectAccessLevels access) => access.Of(projectId) == ProjectAccess.Private && !grant.CoversPrivateProjects && !grant.ProjectIds.Contains(projectId.Value);

    private static bool AllowsProjectDimension(RoleScopeGrant grant, ResourceScopeTarget target)
    {
        if (!IsProjectDimensionRestricted(grant)) return true;

        if (IsBound(target.ProjectId)) return grant.ProjectIds.Contains(target.ProjectId.Value) || ListsGroup(grant, target.ProjectGroupId);

        return !IsBound(target.ProjectGroupId) || ListsGroup(grant, target.ProjectGroupId);
    }

    private static bool ListsGroup(RoleScopeGrant grant, int? projectGroupId) => IsBound(projectGroupId) && grant.ProjectGroupIds.Contains(projectGroupId.Value);

    private static bool AllowsEnvironment(RoleScopeGrant grant, int? environmentId) => !IsEnvironmentRestricted(grant) || !IsBound(environmentId) || grant.EnvironmentIds.Contains(environmentId.Value);
}
