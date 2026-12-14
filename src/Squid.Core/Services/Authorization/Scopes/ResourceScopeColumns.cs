using System.Linq.Expressions;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>Which columns of an entity place it in a project, a project group and an environment. A missing column does not restrict.</summary>
public sealed record ResourceScopeColumns<T>(Expression<Func<T, int?>> Project = null, Expression<Func<T, int?>> ProjectGroup = null, Expression<Func<T, int?>> Environment = null);

/// <summary>
/// How every entity a list query returns is placed for role scopes. An entity whose placement is a set (a machine in several environments)
/// is filtered in memory from its placements; every other entity is filtered in the database from its columns.
/// </summary>
public static class ResourceScopeColumnMap
{
    private static readonly Dictionary<Type, object> Columns = new()
    {
        [typeof(Project)] = new ResourceScopeColumns<Project>(Project: p => p.Id),
        [typeof(ProjectGroup)] = new ResourceScopeColumns<ProjectGroup>(ProjectGroup: g => g.Id),
        [typeof(DeploymentEnvironment)] = new ResourceScopeColumns<DeploymentEnvironment>(Environment: e => e.Id),
        [typeof(Release)] = new ResourceScopeColumns<Release>(Project: r => r.ProjectId),
        [typeof(Channel)] = new ResourceScopeColumns<Channel>(Project: c => c.ProjectId),
        [typeof(DeploymentProcess)] = new ResourceScopeColumns<DeploymentProcess>(Project: p => p.ProjectId),
        [typeof(Deployment)] = new ResourceScopeColumns<Deployment>(Project: d => d.ProjectId, Environment: d => d.EnvironmentId),
        [typeof(ServerTask)] = new ResourceScopeColumns<ServerTask>(Project: t => t.ProjectId, Environment: t => t.EnvironmentId),
        [typeof(Event)] = new ResourceScopeColumns<Event>(Project: e => e.ProjectId, Environment: e => e.EnvironmentId),
        [typeof(VariableSet)] = new ResourceScopeColumns<VariableSet>(
            Project: v => v.OwnerType == VariableSetOwnerType.Project ? v.OwnerId : v.OwnerType == VariableSetOwnerType.Runbook ? int.MaxValue : null,
            Environment: v => v.OwnerType == VariableSetOwnerType.Environment ? v.OwnerId : v.OwnerType == VariableSetOwnerType.Runbook ? int.MaxValue : null),
        [typeof(ResourceScopeTarget)] = new ResourceScopeColumns<ResourceScopeTarget>(Project: t => t.ProjectId, ProjectGroup: t => t.ProjectId == null ? t.ProjectGroupId : null, Environment: t => t.EnvironmentId)
    };

    private static readonly Dictionary<Type, object> Placements = new()
    {
        [typeof(Machine)] = (Func<Machine, IEnumerable<ResourceScopeTarget>>)(m => DeploymentTargetFinder.ParseIds(m.EnvironmentIds).Select(e => new ResourceScopeTarget(EnvironmentId: e)))
    };

    public static IReadOnlyCollection<Type> ColumnTypes => Columns.Keys;

    public static IReadOnlyCollection<Type> PlacementTypes => Placements.Keys;

    public static ResourceScopeColumns<T> ColumnsOf<T>() => Columns.TryGetValue(typeof(T), out var columns) ? (ResourceScopeColumns<T>)columns : throw new MissingResourceScopeColumnsException(typeof(T));

    public static Func<T, IEnumerable<ResourceScopeTarget>> PlacementsOf<T>() => Placements.TryGetValue(typeof(T), out var placements) ? (Func<T, IEnumerable<ResourceScopeTarget>>)placements : null;
}
