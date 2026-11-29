using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class InterruptionScopeResolver(IRepository repository) : IResourceScopeResolver
{
    public ResourceKind Kind => ResourceKind.Interruption;

    public async Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await (from interruption in repository.QueryNoTracking<DeploymentInterruption>(i => idList.Contains(i.Id))
            join deployment in repository.QueryNoTracking<Deployment>() on interruption.DeploymentId equals deployment.Id
            join project in repository.QueryNoTracking<Project>() on deployment.ProjectId equals project.Id
            select new { project.Id, project.ProjectGroupId, deployment.EnvironmentId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Of(r.Id, r.ProjectGroupId, r.EnvironmentId)).Distinct().ToList();
    }
}
