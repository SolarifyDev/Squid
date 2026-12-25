namespace Squid.Core.Services.Machines.Exceptions;

/// <summary>
/// The enrollment ticket already enrolled a target (or another registration with it is still running), and this registration is not that
/// target registering again. A ticket enrolls one target; the cure is a new ticket.
/// </summary>
public sealed class TargetEnrollmentTicketUsedException() : InvalidOperationException("The enrollment ticket was already used to enroll a target; a ticket enrolls one. Ask for a new one")
{
    public const string ErrorKind = "EnrollmentTicketUsed";
}
