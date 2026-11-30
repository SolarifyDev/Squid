using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class MachinePolicyScopeResolver(IRepository repository) : SpaceOnlyResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.MachinePolicy;

    // The default policy is stored in space 1 but every space's machines use it, so it belongs to every space.
    protected override async Task<List<(int Id, int? SpaceId)>> ReadSpacesAsync(List<int> ids, CancellationToken ct)
    {
        var rows = await repository.QueryNoTracking<MachinePolicy>(p => ids.Contains(p.Id)).Select(p => new { p.Id, p.SpaceId, p.IsDefault }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => (r.Id, r.IsDefault ? (int?)null : r.SpaceId)).ToList();
    }
}
