using Squid.Core.Persistence.Db;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Machines.Enrollment;

public interface ITargetEnrollmentTicketRevoker : IScopedDependency
{
    /// <summary>Revokes the ticket the command names in its space, used or not, and audits it; revoking it again changes nothing.</summary>
    Task<TargetEnrollmentTicketRevocationDto> RevokeAsync(RevokeTargetEnrollmentTicketCommand command, CancellationToken ct);
}

public sealed class TargetEnrollmentTicketRevoker(ITargetEnrollmentTicketUses uses, ICurrentUser currentUser, IEventService events, IUnitOfWork unitOfWork) : ITargetEnrollmentTicketRevoker
{
    public async Task<TargetEnrollmentTicketRevocationDto> RevokeAsync(RevokeTargetEnrollmentTicketCommand command, CancellationToken ct)
    {
        var revokedBy = currentUser.Id ?? throw new TargetEnrollmentTicketNotFoundException(command.TicketId, command.SpaceId);
        var use = await uses.RevokeAsync(command.TicketId, command.SpaceId, revokedBy, ct).ConfigureAwait(false) ?? throw new TargetEnrollmentTicketNotFoundException(command.TicketId, command.SpaceId);

        await RecordRevokedAsync(command, use, ct).ConfigureAwait(false);

        return new TargetEnrollmentTicketRevocationDto { TicketId = command.TicketId, MachineId = use.MachineId, RevokedAt = use.RevokedAt ?? DateTimeOffset.UtcNow };
    }

    private async Task RecordRevokedAsync(RevokeTargetEnrollmentTicketCommand command, TargetEnrollmentTicketUse use, CancellationToken ct)
    {
        await events.RecordAsync(new RecordEventRequest { Category = EventCategory.TargetEnrollmentTicketRevoked, SpaceId = command.SpaceId, MachineId = use.MachineId, References = new Squid.Message.Models.Machines.TargetEnrollmentEventReferences { TicketId = command.TicketId, MachineId = use.MachineId } }, ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
