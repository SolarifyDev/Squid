namespace Squid.Core.Services.Machines.Exceptions;

/// <summary>
/// The request a ticket was presented with asks for something the ticket does not authorize: another operation, kind, space, set of environments
/// or roles, name or subscription, a machine policy, or a target that already exists. <see cref="Field"/> names what differs; nothing was registered.
/// </summary>
public sealed class TargetEnrollmentOutsideTicketException(string field) : InvalidOperationException($"The enrollment ticket does not authorize this request: its {field} is not the one the ticket was issued for")
{
    public const string ErrorKind = "EnrollmentOutsideTicket";

    public string Field { get; } = field;
}
