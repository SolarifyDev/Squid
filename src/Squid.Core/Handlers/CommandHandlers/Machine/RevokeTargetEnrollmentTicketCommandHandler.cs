using Squid.Core.Services.Machines.Enrollment;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Handlers.CommandHandlers.Machine;

public class RevokeTargetEnrollmentTicketCommandHandler(ITargetEnrollmentTicketRevoker revoker) : ICommandHandler<RevokeTargetEnrollmentTicketCommand, RevokeTargetEnrollmentTicketResponse>
{
    public async Task<RevokeTargetEnrollmentTicketResponse> Handle(IReceiveContext<RevokeTargetEnrollmentTicketCommand> context, CancellationToken cancellationToken)
    {
        var data = await revoker.RevokeAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new RevokeTargetEnrollmentTicketResponse { Data = data };
    }
}
