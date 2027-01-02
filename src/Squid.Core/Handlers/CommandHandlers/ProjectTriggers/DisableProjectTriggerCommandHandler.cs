using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Handlers.CommandHandlers.ProjectTriggers;

public class DisableProjectTriggerCommandHandler(IProjectTriggerManagementService projectTriggerManagementService)
    : ICommandHandler<DisableProjectTriggerCommand, DisableProjectTriggerResponse>
{
    public async Task<DisableProjectTriggerResponse> Handle(IReceiveContext<DisableProjectTriggerCommand> context, CancellationToken cancellationToken)
    {
        var data = await projectTriggerManagementService.DisableAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new DisableProjectTriggerResponse { Data = data };
    }
}
