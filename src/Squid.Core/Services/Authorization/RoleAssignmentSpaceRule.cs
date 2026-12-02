using Squid.Core.Services.Authorization.Exceptions;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

/// <summary>
/// Where a team's role assignment may grant: a space team (space &gt; 0) only in its own space; a system team (space 0) in any space or at
/// system level (no space). A scope of an assignment in a space names only resources of that space, or of no space.
/// </summary>
public static class RoleAssignmentSpaceRule
{
    public static bool Allows(int teamSpaceId, int? assignmentSpaceId) => teamSpaceId <= 0 || assignmentSpaceId == teamSpaceId;

    /// <summary>The refusal of an assignment <see cref="Allows"/> rejects.</summary>
    public static InvalidOperationException Refusal(int teamId, int teamSpaceId, int? assignmentSpaceId) => assignmentSpaceId == null ? new SystemRoleAssignmentToSpaceTeamException(teamId, teamSpaceId) : new RoleAssignmentInAnotherSpaceException(teamId, teamSpaceId, assignmentSpaceId.Value);

    /// <summary>The ids of the found resources that sit in a space other than <paramref name="assignmentSpaceId"/>, in id order.</summary>
    public static List<int> ForeignIds(IEnumerable<LocatedResource> located, int assignmentSpaceId) => located.Where(r => r.SpaceId != null && r.SpaceId != assignmentSpaceId).Select(r => r.Id).Distinct().Order().ToList();
}
