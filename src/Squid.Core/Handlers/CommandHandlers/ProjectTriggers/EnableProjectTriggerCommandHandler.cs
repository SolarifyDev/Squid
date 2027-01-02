using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Handlers.CommandHandlers.ProjectTriggers;

public class EnableProjectTriggerCommandHandler(IProjectTriggerManagementService projectTriggerManagementService)
    : ICommandHandler<EnableProjectTriggerCommand, EnableProjectTriggerResponse>
{
    public async Task<EnableProjectTriggerResponse> Handle(IReceiveContext<EnableProjectTriggerCommand> context, CancellationToken cancellationToken)
    {
        var data = await projectTriggerManagementService.EnableAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new EnableProjectTriggerResponse { Data = data };
    }
}
