using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Teams.Exceptions;

/// <summary>Thrown when a team does not exist. An <see cref="InvalidOperationException"/> with the message legacy routes always answered; canonical routes answer 404.</summary>
public sealed class TeamNotFoundException(int teamId) : InvalidOperationException($"Team {teamId} not found"), IResourceNotFoundException
{
    public int TeamId { get; } = teamId;
}
