using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class MachinePolicyScopeResolver(IRepository repository) : SpaceOnlyResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.MachinePolicy;

    // A policy keeps its space once it has one; one stored without a space is moved to the default space at the next start, so it is not fixed.
    protected override async Task<List<SpaceOwner>> ReadSpacesAsync(List<int> ids, CancellationToken ct)
    {
        var rows = await repository.QueryNoTracking<MachinePolicy>(p => ids.Contains(p.Id)).Select(p => new { p.Id, p.SpaceId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => new SpaceOwner(r.Id, r.SpaceId, SpaceIsFixed: r.SpaceId > 0)).ToList();
    }
}
