namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>Thrown when a space team is assigned a role at system level: only a system team holds roles outside a single space. Answers 400.</summary>
public sealed class SystemRoleAssignmentToSpaceTeamException(int teamId, int teamSpaceId) : InvalidOperationException($"Team {teamId} belongs to space {teamSpaceId}; its roles can only be assigned in space {teamSpaceId}, not at system level")
{
    public int TeamId { get; } = teamId;

    public int TeamSpaceId { get; } = teamSpaceId;
}
