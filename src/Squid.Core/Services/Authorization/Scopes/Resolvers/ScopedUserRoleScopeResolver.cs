using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class ScopedUserRoleScopeResolver(IRepository repository) : SpaceOnlyResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.ScopedUserRole;

    // An assignment of a system team is part of that team.
    public override bool IsSystemWhenSpaceless => true;

    // A role assignment belongs to its team's space, not to the space it grants in: teams are given roles in any space (the team settings
    // page offers every space), so an assignment granting in another space than its team's is legitimate data its team's managers manage.
    protected override async Task<List<SpaceOwner>> ReadSpacesAsync(List<int> ids, CancellationToken ct)
    {
        var rows = await (from assignment in repository.QueryNoTracking<ScopedUserRole>(r => ids.Contains(r.Id))
            join team in TeamPlacement.Of(repository, repository.QueryNoTracking<Team>()) on assignment.TeamId equals (int?)team.TeamId
            select new { assignment.Id, Team = team }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        var owners = rows.Select(r => Owner(r.Id, r.Team)).ToList();

        if (owners.Count < ids.Count) owners.AddRange(await ReadPersonGrantSpacesAsync(ids, ct).ConfigureAwait(false));

        return owners;
    }

    // A role held by one person belongs to the space it is held in.
    private async Task<List<SpaceOwner>> ReadPersonGrantSpacesAsync(List<int> ids, CancellationToken ct)
    {
        var rows = await repository.QueryNoTracking<ScopedUserRole>(r => ids.Contains(r.Id) && r.UserId != null).Select(r => new { r.Id, r.SpaceId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => new SpaceOwner(r.Id, r.SpaceId, SpaceIsFixed: true)).ToList();
    }

    private static SpaceOwner Owner(int id, TeamPlacement.Facts facts)
    {
        var (spaceId, spaceIsFixed) = TeamPlacement.Place(facts);

        return new SpaceOwner(id, spaceId, spaceIsFixed);
    }
}
