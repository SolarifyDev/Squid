using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Core.Services.DeploymentExecution.Filtering;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class MachineScopeResolver(IRepository repository) : IResourceScopeResolver
{
    public ResourceKind Kind => ResourceKind.Machine;

    // A machine sits in every environment it belongs to, so a caller must be allowed in all of them.
    public async Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var environmentLists = await repository.QueryNoTracking<Machine>(m => idList.Contains(m.Id)).Select(m => m.EnvironmentIds).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return environmentLists.SelectMany(DeploymentTargetFinder.ParseIds).Distinct().Select(ScopePlacement.OfEnvironment).ToList();
    }
}
