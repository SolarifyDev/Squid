using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class TeamScopeResolver(IRepository repository) : SpaceOnlyResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.Team;

    public override bool IsSystemWhenSpaceless => true;

    // A team of space 0 (the built-in teams, each space's owners team) is a system team, shared by every space.
    protected override async Task<List<(int Id, int? SpaceId)>> ReadSpacesAsync(List<int> ids, CancellationToken ct)
    {
        var rows = await repository.QueryNoTracking<Team>(t => ids.Contains(t.Id)).Select(t => new { t.Id, t.SpaceId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => (r.Id, (int?)r.SpaceId)).ToList();
    }
}
