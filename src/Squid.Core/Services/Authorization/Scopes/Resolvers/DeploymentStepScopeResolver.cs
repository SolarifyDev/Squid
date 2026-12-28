using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class DeploymentStepScopeResolver(IRepository repository) : LocatingResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.DeploymentStep;

    public override bool IsInsideAProject => true;

    // A step has no space of its own: it lives in its process's.
    public override async Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await (from step in repository.QueryNoTracking<DeploymentStep>(s => idList.Contains(s.Id))
            join process in repository.QueryNoTracking<DeploymentProcess>() on step.ProcessId equals process.Id
            join project in repository.QueryNoTracking<Project>() on process.ProjectId equals project.Id into projects
            from project in projects.DefaultIfEmpty()
            select new { step.Id, process.SpaceId, process.ProjectId, ProjectGroupId = project == null ? 0 : project.ProjectGroupId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Locate(Kind, r.Id, r.SpaceId, ScopePlacement.Of(r.ProjectId, r.ProjectGroupId))).ToList();
    }
}
