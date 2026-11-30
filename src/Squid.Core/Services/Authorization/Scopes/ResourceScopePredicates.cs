using System.Linq.Expressions;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>
/// Turns the visible scope of the granting roles into a predicate over an entity's scope columns: the entity is visible when one role sees
/// it, and a role sees it when every column its scope restricts holds a listed id (or holds none: not bound to that kind). Grants passed in
/// are VISIBILITY grants: their project ids already include the projects of their groups, and their group ids the groups of their projects.
/// When some role restricts nothing the entity's columns carry, no predicate is produced and the query is left untouched.
/// </summary>
public static class ResourceScopePredicates
{
    public static Expression<Func<T, bool>> Build<T>(IReadOnlyList<RoleScopeGrant> visibilityGrants, ResourceScopeColumns<T> columns)
    {
        var parameter = Expression.Parameter(typeof(T), "entity");
        var perGrant = visibilityGrants.Select(grant => GrantPredicate(grant, columns, parameter)).ToList();

        if (perGrant.Any(predicate => predicate == null)) return null;
        if (perGrant.Count == 0) return Expression.Lambda<Func<T, bool>>(Expression.Constant(false), parameter);

        return Expression.Lambda<Func<T, bool>>(perGrant.Aggregate(Expression.OrElse), parameter);
    }

    private static Expression GrantPredicate<T>(RoleScopeGrant grant, ResourceScopeColumns<T> columns, ParameterExpression parameter)
    {
        var checks = new List<Expression>();

        if (ResourceScopeRules.IsProjectDimensionRestricted(grant))
        {
            AddCheck(checks, columns.Project, grant.ProjectIds, parameter);
            AddCheck(checks, columns.ProjectGroup, grant.ProjectGroupIds, parameter);
        }

        if (ResourceScopeRules.IsEnvironmentRestricted(grant)) AddCheck(checks, columns.Environment, grant.EnvironmentIds, parameter);

        return checks.Count == 0 ? null : checks.Aggregate(Expression.AndAlso);
    }

    private static void AddCheck<T>(List<Expression> checks, Expression<Func<T, int?>> column, IReadOnlySet<int> allowed, ParameterExpression parameter)
    {
        if (column != null) checks.Add(UnboundOrListed(new ParameterReplacer(column.Parameters[0], parameter).Visit(column.Body), allowed));
    }

    // value == null || value <= 0 || allowed.Contains(value.Value)
    private static Expression UnboundOrListed(Expression value, IReadOnlySet<int> allowed)
    {
        var isNull = Expression.Equal(value, Expression.Constant(null, typeof(int?)));
        var isUnbound = Expression.LessThanOrEqual(value, Expression.Constant(0, typeof(int?)));
        var isListed = Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(int)], Expression.Constant(allowed.ToArray()), Expression.Property(value, nameof(Nullable<int>.Value)));

        return Expression.OrElse(Expression.OrElse(isNull, isUnbound), isListed);
    }

    private sealed class ParameterReplacer(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
