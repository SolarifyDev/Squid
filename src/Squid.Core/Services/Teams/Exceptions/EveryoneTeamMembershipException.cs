using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Teams.Exceptions;

/// <summary>Thrown when a member is added to or removed from the Everyone team, whose members are every user. An <see cref="InvalidOperationException"/> with the message legacy routes always answered; canonical routes answer 409.</summary>
public sealed class EveryoneTeamMembershipException(string change) : InvalidOperationException($"Cannot manually {change} the Everyone team"), IResourceConflictException
{
    public const string Add = "add members to";

    public const string Remove = "remove members from";
}
