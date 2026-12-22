namespace Squid.Core.Services.Machines.Exceptions;

/// <summary>
/// The enrollment ticket is malformed, of another version, not signed by this server, or its issuer can no longer act (user disabled, API key
/// revoked). The message never says which, so the answer cannot be used to probe tickets. The cure is a new ticket.
/// </summary>
public sealed class TargetEnrollmentTicketInvalidException() : InvalidOperationException("The enrollment ticket is not valid; ask for a new one")
{
    public const string ErrorKind = "EnrollmentTicketInvalid";
}
