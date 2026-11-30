using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class ScopedUserRoleScopeResolver(IRepository repository) : SpaceOnlyResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.ScopedUserRole;

    // A role assignment belongs to the space it grants in, or, when it grants at system level, to its team's space.
    protected override async Task<List<(int Id, int? SpaceId)>> ReadSpacesAsync(List<int> ids, CancellationToken ct)
    {
        var rows = await (from assignment in repository.QueryNoTracking<ScopedUserRole>(r => ids.Contains(r.Id))
            join team in repository.QueryNoTracking<Team>() on assignment.TeamId equals team.Id
            select new { assignment.Id, assignment.SpaceId, TeamSpaceId = team.SpaceId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => (r.Id, (int?)(r.SpaceId ?? r.TeamSpaceId))).ToList();
    }
}
