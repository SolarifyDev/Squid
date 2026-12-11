using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class TeamScopeResolver(IRepository repository) : SpaceOnlyResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.Team;

    public override bool IsSystemWhenSpaceless => true;

    // A team of space 0 is a system team, shared by every space, unless it is one space's owners team (see TeamPlacement).
    protected override async Task<List<SpaceOwner>> ReadSpacesAsync(List<int> ids, CancellationToken ct)
    {
        var rows = await TeamPlacement.Of(repository, repository.QueryNoTracking<Team>(t => ids.Contains(t.Id))).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => Owner(r.TeamId, r)).ToList();
    }

    private static SpaceOwner Owner(int id, TeamPlacement.Facts facts)
    {
        var (spaceId, spaceIsFixed) = TeamPlacement.Place(facts);

        return new SpaceOwner(id, spaceId, spaceIsFixed);
    }
}
