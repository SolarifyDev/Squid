namespace Squid.Core.Services.Machines.Exceptions;

/// <summary>The enrollment ticket was revoked: no registration presents it any more, its own target's included. The cure is a new ticket.</summary>
public sealed class TargetEnrollmentTicketRevokedException(DateTimeOffset revokedAt) : InvalidOperationException($"The enrollment ticket was revoked at {revokedAt:O}; ask for a new one")
{
    public const string ErrorKind = "EnrollmentTicketRevoked";

    public DateTimeOffset RevokedAt { get; } = revokedAt;
}
