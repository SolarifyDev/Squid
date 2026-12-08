namespace Squid.Core.Services.Machines.Exceptions;

/// <summary>The enrollment ticket named belongs to another space than the request's; nothing was revoked.</summary>
public sealed class TargetEnrollmentTicketNotFoundException(string ticketId, int spaceId) : InvalidOperationException($"Enrollment ticket {ticketId} was not found in space {spaceId}")
{
    public string TicketId { get; } = ticketId;

    public int SpaceId { get; } = spaceId;
}
