using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class DeploymentProcessScopeResolver(IRepository repository) : IResourceScopeResolver
{
    public ResourceKind Kind => ResourceKind.DeploymentProcess;

    public async Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await (from item in repository.QueryNoTracking<DeploymentProcess>(x => idList.Contains(x.Id))
            join project in repository.QueryNoTracking<Project>() on item.ProjectId equals project.Id
            select new { project.Id, project.ProjectGroupId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Of(r.Id, r.ProjectGroupId)).Distinct().ToList();
    }
}
