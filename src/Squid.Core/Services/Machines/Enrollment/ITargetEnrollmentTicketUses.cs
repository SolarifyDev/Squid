using Squid.Message.Models.Machines;

namespace Squid.Core.Services.Machines.Enrollment;

/// <summary>
/// The enrollment tickets registrations took. A ticket is taken once, by the registration enrolling its target; a registration that fails gives it
/// back, and one that never finished gives it up after the take lease, so the installer can run again while the ticket lives; one that enrolled
/// its target keeps it for good, with that target, until the ticket is revoked. Every write commits at once on a connection of its own, so two
/// registrations on two pods cannot both take a ticket.
/// </summary>
public interface ITargetEnrollmentTicketUses : IScopedDependency
{
    /// <summary>Takes the ticket for its first registration; false when another registration holds it (enrolled, or enrolling within the lease) or it was revoked.</summary>
    Task<bool> TryTakeAsync(TargetEnrollmentTicketPayload ticket, CancellationToken ct);

    /// <summary>Keeps the ticket taken for good, with the target it enrolled.</summary>
    Task CompleteAsync(TargetEnrollmentTicketPayload ticket, int machineId, CancellationToken ct);

    /// <summary>Gives back a ticket whose first registration failed.</summary>
    Task ReleaseAsync(TargetEnrollmentTicketPayload ticket, CancellationToken ct);

    /// <summary>What became of the ticket; null when no registration holds it (never taken, given back, or a take past its lease).</summary>
    Task<TargetEnrollmentTicketUse> FindAsync(string ticketId, CancellationToken ct);

    /// <summary>Revokes the ticket in <paramref name="spaceId"/> (again is a no-op); null when it is a ticket of another space.</summary>
    Task<TargetEnrollmentTicketUse> RevokeAsync(string ticketId, int spaceId, int revokedBy, CancellationToken ct);
}

/// <summary>A ticket a registration holds: the target it enrolled (null while its first registration runs), and when it was revoked.</summary>
public sealed record TargetEnrollmentTicketUse(int? MachineId, DateTimeOffset? RevokedAt = null)
{
    public bool IsRevoked => RevokedAt != null;
}
