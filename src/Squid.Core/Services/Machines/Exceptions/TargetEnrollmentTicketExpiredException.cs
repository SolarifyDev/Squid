namespace Squid.Core.Services.Machines.Exceptions;

/// <summary>The enrollment ticket was valid but its lifetime ended before it enrolled a target; nothing was registered. The cure is a new ticket.</summary>
public sealed class TargetEnrollmentTicketExpiredException(DateTimeOffset expiredAt) : InvalidOperationException($"The enrollment ticket expired at {expiredAt:O}; ask for a new one")
{
    public const string ErrorKind = "EnrollmentTicketExpired";

    public DateTimeOffset ExpiredAt { get; } = expiredAt;
}
