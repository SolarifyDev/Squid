using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class ServerTaskScopeResolver(IRepository repository) : LocatingResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.ServerTask;

    public override bool IsInsideAProject => true;

    // Only deployment tasks carry a project and environment; any other task (health check, upgrade, retention) is bound to neither, and a
    // task created outside any space has none.
    public override async Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await (from task in repository.QueryNoTracking<ServerTask>(t => idList.Contains(t.Id))
            join project in repository.QueryNoTracking<Project>() on task.ProjectId equals project.Id into projects
            from project in projects.DefaultIfEmpty()
            select new { task.Id, task.SpaceId, task.ProjectId, ProjectGroupId = project == null ? 0 : project.ProjectGroupId, task.EnvironmentId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Locate(Kind, r.Id, r.SpaceId, BoundOnly(ScopePlacement.Of(r.ProjectId, r.ProjectGroupId, r.EnvironmentId)))).ToList();
    }

    private static ResourceScopeTarget[] BoundOnly(ResourceScopeTarget target) => target.ProjectId.HasValue || target.EnvironmentId.HasValue ? [target] : [];
}
