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
    protected override async Task<List<(int Id, int? SpaceId)>> ReadSpacesAsync(List<int> ids, CancellationToken ct)
    {
        var rows = await (from assignment in repository.QueryNoTracking<ScopedUserRole>(r => ids.Contains(r.Id))
            join team in repository.QueryNoTracking<Team>() on assignment.TeamId equals team.Id
            select new { assignment.Id, TeamSpaceId = team.SpaceId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => (r.Id, (int?)r.TeamSpaceId)).ToList();
    }
}
