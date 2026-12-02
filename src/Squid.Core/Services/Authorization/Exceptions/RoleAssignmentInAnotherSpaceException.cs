namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>Thrown when a space team is assigned a role in a space other than its own: a space team's roles grant only in its space. Answers 400.</summary>
public sealed class RoleAssignmentInAnotherSpaceException(int teamId, int teamSpaceId, int spaceId) : InvalidOperationException($"Team {teamId} belongs to space {teamSpaceId}; its roles can only be assigned in space {teamSpaceId}, not in space {spaceId}")
{
    public int TeamId { get; } = teamId;

    public int TeamSpaceId { get; } = teamSpaceId;

    public int SpaceId { get; } = spaceId;
}
