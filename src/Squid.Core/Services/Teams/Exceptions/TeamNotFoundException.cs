namespace Squid.Core.Services.Teams.Exceptions;

public class TeamNotFoundException(int teamId)
    : InvalidOperationException($"Team {teamId} not found")
{
    public int TeamId { get; } = teamId;
}
