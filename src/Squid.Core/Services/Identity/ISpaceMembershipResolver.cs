using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;

namespace Squid.Core.Services.Identity;

/// <summary>
/// P0-Phase10.3 (audit D.3 / H-19) — resolves whether a user has membership
/// in a given Space via the Team → TeamMember chain.
///
/// <para><b>Why this exists</b>: , the only thing gating cross-
/// space access was that controllers checked authorization-via-permission
/// AGAINST the SpaceId already injected from the X-Space-Id HTTP header.
/// A user in Space-1 could send <c>X-Space-Id: 2</c>, the
/// <see cref="Squid.Core.Middlewares.SpaceScope.SpaceIdInjectionSpecification"/>
/// trusted the header, and the user could read/mutate Space-2 resources
/// despite having NO team membership in Space-2.</para>
///
/// <para>This resolver is consumed by a new gate middleware that runs
/// BEFORE the injection — if the requesting user isn't a member of the
/// requested space, the request is rejected with 403 before any handler
/// sees a Space-2 SpaceId.</para>
/// </summary>
public interface ISpaceMembershipResolver : IScopedDependency
{
    /// <summary>
    /// True iff <paramref name="userId"/> has at least one
    /// <see cref="TeamMember"/> row whose <see cref="Team"/> belongs to
    /// <paramref name="spaceId"/>, or holds a role there through a team or in person.
    /// </summary>
    Task<bool> IsMemberAsync(int userId, int spaceId, CancellationToken ct = default);

    /// <summary>Which of <paramref name="spaceIds"/> <paramref name="userId"/> is a member of, by the same paths as <see cref="IsMemberAsync"/>, in three queries whatever the number of spaces.</summary>
    Task<IReadOnlySet<int>> GetMemberSpaceIdsAsync(int userId, IReadOnlyCollection<int> spaceIds, CancellationToken ct = default);
}

public sealed class SpaceMembershipResolver : ISpaceMembershipResolver
{
    private readonly IRepository _repository;

    public SpaceMembershipResolver(IRepository repository)
    {
        _repository = repository;
    }

    public async Task<bool> IsMemberAsync(int userId, int spaceId, CancellationToken ct = default)
    {
        // Membership is the UNION of three paths:
        //
        //   Path 1 (direct): User → TeamMember → Team where Team.SpaceId == spaceId.
        //                    Covers space-local teams created inside a Space.
        //
        //   Path 2 (indirect): User → TeamMember → Team → ScopedUserRole where the
        //                      role grant targets the requested space (SpaceId == spaceId)
        //                      OR is system-wide (SpaceId == null). Covers global teams
        //                      (Team.SpaceId = 0) that are bound to specific spaces via
        //                      role assignments — the seeded "Squid Administrators" path
        //                      where the global team owns the default Space via SpaceOwner.
        //
        //   Path 3 (personal): User → ScopedUserRole, a role given to the person alone, even on
        //                      a single project. What it reaches is decided by authorization.
        //
        // CRITICAL: must use ToListAsync / AnyAsync — sync ToList() / Any() on EF
        // blocks the Mediator pipeline thread, which on a hot HTTP path can
        // exhaust the threadpool under bursty load. Same async-discipline as
        // every other resolver in Squid.Core.
        var userTeamIds = await _repository.Query<TeamMember>(tm => tm.UserId == userId)
            .Select(tm => tm.TeamId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var directMatch = await _repository.Query<Team>(t => t.SpaceId == spaceId)
            .AnyAsync(t => userTeamIds.Contains(t.Id), ct)
            .ConfigureAwait(false);

        if (directMatch) return true;

        var indirectMatch = await _repository
            .Query<ScopedUserRole>(sur => (sur.UserId == userId || (sur.TeamId != null && userTeamIds.Contains(sur.TeamId.Value))) && (sur.SpaceId == spaceId || sur.SpaceId == null))
            .AnyAsync(ct)
            .ConfigureAwait(false);

        return indirectMatch;
    }

    public async Task<IReadOnlySet<int>> GetMemberSpaceIdsAsync(int userId, IReadOnlyCollection<int> spaceIds, CancellationToken ct = default)
    {
        var userTeamIds = await _repository.Query<TeamMember>(tm => tm.UserId == userId).Select(tm => tm.TeamId).ToListAsync(ct).ConfigureAwait(false);

        if (spaceIds.Count == 0) return new HashSet<int>();

        var direct = await _repository.Query<Team>(t => spaceIds.Contains(t.SpaceId) && userTeamIds.Contains(t.Id)).Select(t => t.SpaceId).ToListAsync(ct).ConfigureAwait(false);
        var granted = await _repository.Query<ScopedUserRole>(sur => sur.UserId == userId || (sur.TeamId != null && userTeamIds.Contains(sur.TeamId.Value))).Select(sur => sur.SpaceId).Distinct().ToListAsync(ct).ConfigureAwait(false);

        // A system-wide grant (no space) makes the user a member of every space, as it does for IsMemberAsync.
        if (granted.Contains(null)) return spaceIds.ToHashSet();

        return spaceIds.Where(id => direct.Contains(id) || granted.Contains(id)).ToHashSet();
    }
}
