using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class RunbookRunScopeResolver(IRepository repository) : LocatingResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.RunbookRun;

    public override bool IsInsideAProject => true;

    public override async Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await (from run in repository.QueryNoTracking<RunbookRun>(r => idList.Contains(r.Id))
            join project in repository.QueryNoTracking<Project>()
                on new { run.ProjectId, run.SpaceId } equals new { ProjectId = project.Id, project.SpaceId } into projects
            from project in projects.DefaultIfEmpty()
            select new { run.Id, run.SpaceId, run.ProjectId, ProjectGroupId = project == null ? 0 : project.ProjectGroupId, run.EnvironmentId })
            .TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Locate(Kind, r.Id, r.SpaceId, ScopePlacement.Of(r.ProjectId, r.ProjectGroupId, r.EnvironmentId))).ToList();
    }
}
