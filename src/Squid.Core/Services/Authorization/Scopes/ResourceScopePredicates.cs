using System.Linq.Expressions;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>What a predicate looks up: the projects for their groups, and the access settings, which outlive their projects.</summary>
public sealed record ScopedProjects(IQueryable<Project> Projects, IQueryable<ProjectAccessSetting> Settings);

/// <summary>
/// Turns the scope of the granting roles into a predicate over an entity's scope columns: the entity is visible when one role sees it, and a
/// role sees it when every column its scope restricts holds an id it reaches (or holds none: not bound to that kind). A role reaches the
/// projects it lists and the projects of its groups, and sees the groups of the projects it lists (to navigate to them); a private project
/// only when listed. What depends on a project's group or access is looked up in <paramref name="world"/> inside the same query, never
/// read ahead. When some role restricts nothing the entity's columns carry, no predicate is produced and the query is left untouched.
/// </summary>
public static class ResourceScopePredicates
{
    public static Expression<Func<T, bool>> Build<T>(IReadOnlyList<RoleScopeGrant> grants, ResourceScopeColumns<T> columns, ScopedProjects world)
    {
        var parameter = Expression.Parameter(typeof(T), "entity");
        var perGrant = grants.Where(grant => SaysSomethingAbout(grant, columns)).Select(grant => GrantPredicate(grant, columns, world, parameter)).ToList();

        if (perGrant.Any(predicate => predicate == null)) return null;
        if (perGrant.Count == 0) return Expression.Lambda<Func<T, bool>>(Expression.Constant(false), parameter);

        return Expression.Lambda<Func<T, bool>>(perGrant.Aggregate(Expression.OrElse), parameter);
    }

    // Seeing open projects says nothing about what is placed in no project, such as an environment.
    private static bool SaysSomethingAbout<T>(RoleScopeGrant grant, ResourceScopeColumns<T> columns) => !grant.OpenProjectsOnly || columns.Project != null || columns.ProjectGroup != null;

    private static Expression GrantPredicate<T>(RoleScopeGrant grant, ResourceScopeColumns<T> columns, ScopedProjects world, ParameterExpression parameter)
    {
        var checks = new List<Expression>();

        AddCheck(checks, columns.Project, ReachesProject(grant, world), parameter);
        AddCheck(checks, columns.ProjectGroup, SeesProjectGroup(grant, world), parameter);
        AddCheck(checks, columns.Environment, ReachesEnvironment(grant), parameter);

        return checks.Count == 0 ? null : checks.Aggregate(Expression.AndAlso);
    }

    // Null when the grant does not restrict projects at all.
    private static Expression<Func<int?, bool>> ReachesProject(RoleScopeGrant grant, ScopedProjects world)
    {
        var (projects, settings) = world;

        if (grant.OpenProjectsOnly) return id => settings.Any(a => a.ProjectId == id && a.Access == ProjectAccess.Open);

        if (!ResourceScopeRules.IsProjectDimensionRestricted(grant)) return grant.CoversPrivateProjects ? null : id => id == null || id <= 0 || !settings.Any(a => a.ProjectId == id && a.Access == ProjectAccess.Private);

        var listed = grant.ProjectIds.ToArray();
        var groups = grant.ProjectGroupIds.ToArray();

        if (groups.Length == 0) return id => id == null || id <= 0 || listed.Contains(id.Value);
        if (grant.CoversPrivateProjects) return id => id == null || id <= 0 || listed.Contains(id.Value) || projects.Any(p => p.Id == id && groups.Contains(p.ProjectGroupId));

        return id => id == null || id <= 0 || listed.Contains(id.Value) || (projects.Any(p => p.Id == id && groups.Contains(p.ProjectGroupId)) && !settings.Any(a => a.ProjectId == id && a.Access == ProjectAccess.Private));
    }

    private static Expression<Func<int?, bool>> SeesProjectGroup(RoleScopeGrant grant, ScopedProjects world)
    {
        var (projects, settings) = world;

        if (grant.OpenProjectsOnly) return id => projects.Any(p => p.ProjectGroupId == id && settings.Any(a => a.ProjectId == p.Id && a.Access == ProjectAccess.Open));

        if (!ResourceScopeRules.IsProjectDimensionRestricted(grant)) return null;

        var listed = grant.ProjectIds.ToArray();
        var groups = grant.ProjectGroupIds.ToArray();

        if (listed.Length == 0) return id => id == null || id <= 0 || groups.Contains(id.Value);

        return id => id == null || id <= 0 || groups.Contains(id.Value) || projects.Any(p => p.ProjectGroupId == id && listed.Contains(p.Id));
    }

    private static Expression<Func<int?, bool>> ReachesEnvironment(RoleScopeGrant grant)
    {
        if (!ResourceScopeRules.IsEnvironmentRestricted(grant)) return null;

        var listed = grant.EnvironmentIds.ToArray();

        return id => id == null || id <= 0 || listed.Contains(id.Value);
    }

    private static void AddCheck<T>(List<Expression> checks, Expression<Func<T, int?>> column, Expression<Func<int?, bool>> check, ParameterExpression parameter)
    {
        if (column == null || check == null) return;

        var value = new ParameterReplacer(column.Parameters[0], parameter).Visit(column.Body);

        checks.Add(new ParameterReplacer(check.Parameters[0], value).Visit(check.Body));
    }

    private sealed class ParameterReplacer(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
