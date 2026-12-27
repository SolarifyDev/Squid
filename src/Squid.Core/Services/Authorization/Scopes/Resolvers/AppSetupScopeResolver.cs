using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

/// <summary>A run that publishes an app sits in the app's project; one that has no app yet only in its space, and then the runs' own service shows it to nobody but whoever started it.</summary>
public sealed class AppSetupScopeResolver(IRepository repository) : LocatingResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.AppSetup;

    public override bool IsInsideAProject => true;

    public override async Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await (from run in repository.QueryNoTracking<AppSetupRun>(r => idList.Contains(r.Id))
            join project in repository.QueryNoTracking<Project>() on run.ProjectId equals project.Id into projects
            from project in projects.DefaultIfEmpty()
            select new { run.Id, run.SpaceId, run.ProjectId, ProjectGroupId = project == null ? 0 : project.ProjectGroupId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => r.ProjectId is { } projectId ? ScopePlacement.Locate(Kind, r.Id, r.SpaceId, ScopePlacement.Of(projectId, r.ProjectGroupId)) : ScopePlacement.Locate(Kind, r.Id, r.SpaceId)).ToList();
    }
}
