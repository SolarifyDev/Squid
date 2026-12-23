using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class InterruptionScopeResolver(IRepository repository) : LocatingResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.Interruption;

    public override bool IsInsideAProject => true;

    public override async Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await (from interruption in repository.QueryNoTracking<DeploymentInterruption>(i => idList.Contains(i.Id))
            join deployment in repository.QueryNoTracking<Deployment>() on interruption.DeploymentId equals deployment.Id
            join project in repository.QueryNoTracking<Project>() on deployment.ProjectId equals project.Id into projects
            from project in projects.DefaultIfEmpty()
            select new { interruption.Id, interruption.SpaceId, deployment.ProjectId, ProjectGroupId = project == null ? 0 : project.ProjectGroupId, deployment.EnvironmentId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Locate(Kind, r.Id, r.SpaceId, ScopePlacement.Of(r.ProjectId, r.ProjectGroupId, r.EnvironmentId))).ToList();
    }
}
