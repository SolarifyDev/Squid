using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class ExternalFeedScopeResolver(IRepository repository) : SpaceOnlyResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.ExternalFeed;

    protected override async Task<List<(int Id, int? SpaceId)>> ReadSpacesAsync(List<int> ids, CancellationToken ct)
    {
        var rows = await repository.QueryNoTracking<ExternalFeed>(f => ids.Contains(f.Id)).Select(f => new { f.Id, f.SpaceId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => (r.Id, (int?)r.SpaceId)).ToList();
    }
}
