using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>
/// Combines what each scoped property of one message resolved to into the targets the caller must be allowed on. A deployment of release R
/// to environment E is ONE target (R's project in E), so a role granting the project and another role granting the environment do not add
/// up to permission for the pair. Targets of the same property stay separate (deleting two projects is two targets). When two properties
/// disagree (a project id and a release of another project), both placements are kept, so the check can only get stricter.
/// </summary>
public static class ResourceScopeTargets
{
    private sealed record ProjectFacet(int? ProjectId, int? ProjectGroupId);

    public static IReadOnlyList<ResourceScopeTarget> Combine(IReadOnlyList<IReadOnlyList<ResourceScopeTarget>> perProperty)
    {
        IReadOnlyList<ResourceScopeTarget> combined = [new ResourceScopeTarget()];

        foreach (var targets in perProperty.Where(t => t.Count > 0))
            combined = combined.SelectMany(left => targets.SelectMany(right => Merge(left, right))).Distinct().ToList();

        return combined.Where(IsBound).ToList();
    }

    public static IReadOnlyList<ResourceScopeTarget> Merge(ResourceScopeTarget left, ResourceScopeTarget right)
    {
        var projects = UnifyProjects(ProjectOf(left), ProjectOf(right));
        var environments = UnifyEnvironments(left.EnvironmentId, right.EnvironmentId);

        return projects.SelectMany(project => environments.Select(environmentId => new ResourceScopeTarget(project.ProjectId, project.ProjectGroupId, environmentId))).ToList();
    }

    private static bool IsBound(ResourceScopeTarget target) => target.ProjectId.HasValue || target.ProjectGroupId.HasValue || target.EnvironmentId.HasValue;

    private static ProjectFacet ProjectOf(ResourceScopeTarget target) => new(target.ProjectId, target.ProjectGroupId);

    private static bool IsAbsent(ProjectFacet facet) => facet.ProjectId == null && facet.ProjectGroupId == null;

    private static IReadOnlyList<ProjectFacet> UnifyProjects(ProjectFacet left, ProjectFacet right)
    {
        if (IsAbsent(left)) return [right];
        if (IsAbsent(right)) return [left];
        if (!AreCompatible(left, right)) return [left, right];

        return [new ProjectFacet(left.ProjectId ?? right.ProjectId, left.ProjectGroupId ?? right.ProjectGroupId)];
    }

    private static bool AreCompatible(ProjectFacet left, ProjectFacet right) => Agree(left.ProjectId, right.ProjectId) && Agree(left.ProjectGroupId, right.ProjectGroupId);

    private static bool Agree(int? left, int? right) => left == null || right == null || left == right;

    private static IReadOnlyList<int?> UnifyEnvironments(int? left, int? right) => Agree(left, right) ? [left ?? right] : [left, right];
}
