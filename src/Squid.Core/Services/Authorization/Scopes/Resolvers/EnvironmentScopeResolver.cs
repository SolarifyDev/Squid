using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class EnvironmentScopeResolver(IRepository repository) : IResourceScopeResolver
{
    public ResourceKind Kind => ResourceKind.Environment;

    public async Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var found = await repository.QueryNoTracking<Persistence.Entities.Deployments.Environment>(e => idList.Contains(e.Id)).Select(e => e.Id).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return found.Select(ScopePlacement.OfEnvironment).ToList();
    }
}
