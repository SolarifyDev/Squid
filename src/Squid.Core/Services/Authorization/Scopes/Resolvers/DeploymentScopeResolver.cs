using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class DeploymentScopeResolver(IRepository repository) : LocatingResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.Deployment;

    public override bool IsInsideAProject => true;

    public override async Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await (from deployment in repository.QueryNoTracking<Deployment>(d => idList.Contains(d.Id))
            join project in repository.QueryNoTracking<Project>() on deployment.ProjectId equals project.Id into projects
            from project in projects.DefaultIfEmpty()
            select new { deployment.Id, deployment.SpaceId, deployment.ProjectId, ProjectGroupId = project == null ? 0 : project.ProjectGroupId, deployment.EnvironmentId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Locate(Kind, r.Id, r.SpaceId, ScopePlacement.Of(r.ProjectId, r.ProjectGroupId, r.EnvironmentId))).ToList();
    }
}
