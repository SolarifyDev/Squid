using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

/// <summary>
/// Which space a team belongs to. A team of a space belongs to it for good. A team of no space that is exactly one space's owners team and
/// holds no role assigned without a space belongs to that space, so the space's owners manage it; any other team of no space (the built-in
/// administrators team, which a seeded install makes the default space's owners team, the internal service accounts team, an owners team an
/// administrator gave a system-level role) is a system team. The placement of a team of no space depends on data that can change, so it is
/// never fixed.
/// </summary>
internal static class TeamPlacement
{
    /// <summary>What a team's placement is decided from, read for many teams in one query.</summary>
    public sealed class Facts
    {
        public int TeamId { get; init; }
        public int TeamSpaceId { get; init; }
        public int OwnedSpaces { get; init; }
        public int? OwnedSpaceId { get; init; }
        public bool HoldsSystemRole { get; init; }
    }

    /// <summary>The facts of every team of <paramref name="teams"/>, composable into a larger query (each fact is a correlated subquery, never a query per team).</summary>
    public static IQueryable<Facts> Of(IRepository repository, IQueryable<Team> teams)
    {
        var spaces = repository.QueryNoTracking<Space>();
        var assignments = repository.QueryNoTracking<ScopedUserRole>();

        return teams.Select(team => new Facts
        {
            TeamId = team.Id,
            TeamSpaceId = team.SpaceId,
            OwnedSpaces = spaces.Count(space => space.OwnerTeamId == team.Id),
            OwnedSpaceId = spaces.Where(space => space.OwnerTeamId == team.Id).Max(space => (int?)space.Id),
            HoldsSystemRole = assignments.Any(assignment => assignment.TeamId == team.Id && assignment.SpaceId == null)
        });
    }

    public static (int? SpaceId, bool SpaceIsFixed) Place(Facts facts) => facts.TeamSpaceId > 0 ? (facts.TeamSpaceId, true) : (OwnedSpace(facts), false);

    private static int? OwnedSpace(Facts facts) => facts.OwnedSpaces == 1 && !facts.HoldsSystemRole ? facts.OwnedSpaceId : null;
}
