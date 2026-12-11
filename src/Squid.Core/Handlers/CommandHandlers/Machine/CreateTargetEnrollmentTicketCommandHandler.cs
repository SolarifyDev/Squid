using Squid.Core.Services.Machines.Enrollment;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Handlers.CommandHandlers.Machine;

public class CreateTargetEnrollmentTicketCommandHandler(ITargetEnrollmentTicketIssuer issuer) : ICommandHandler<CreateTargetEnrollmentTicketCommand, CreateTargetEnrollmentTicketResponse>
{
    public async Task<CreateTargetEnrollmentTicketResponse> Handle(IReceiveContext<CreateTargetEnrollmentTicketCommand> context, CancellationToken cancellationToken)
    {
        var data = await issuer.IssueAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CreateTargetEnrollmentTicketResponse { Data = data };
    }
}
