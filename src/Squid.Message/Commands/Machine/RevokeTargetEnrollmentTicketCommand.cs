using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

/// <summary>
/// Revokes a target enrollment ticket: from now on no registration presents it, neither a first use nor the target it enrolled registering again
/// (a Kubernetes agent registers on every start of its pod, so it stops starting until it is given a new ticket). The target itself stays.
/// </summary>
[RequiresPermission(Permission.MachineEdit)]
[SpaceLevelResource("names a ticket by its id; the ticket is refused for any other space than the one it was revoked or enrolled in")]
[MessageSummary("Revoke a target enrollment ticket so no registration can use it again.")]
[ChangeRisk(ChangeRisk.High)]
public class RevokeTargetEnrollmentTicketCommand : ICommand, ISpaceScoped
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;

    /// <summary>The ticket's id (ticketId as issuing it answered), never the ticket itself.</summary>
    [FromRouteValue("ticketId")]
    public string TicketId { get; set; }
}

public class RevokeTargetEnrollmentTicketResponse : SquidResponse<TargetEnrollmentTicketRevocationDto>
{
}

public class TargetEnrollmentTicketRevocationDto
{
    public string TicketId { get; set; }

    /// <summary>The target the ticket enrolled; null when it never enrolled one.</summary>
    public int? MachineId { get; set; }

    public DateTimeOffset RevokedAt { get; set; }
}
