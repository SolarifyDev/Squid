using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Handlers.CommandHandlers.ProjectTriggers;

public class UpdateProjectTriggerCommandHandler(IProjectTriggerManagementService projectTriggerManagementService)
    : ICommandHandler<UpdateProjectTriggerCommand, UpdateProjectTriggerResponse>
{
    public async Task<UpdateProjectTriggerResponse> Handle(IReceiveContext<UpdateProjectTriggerCommand> context, CancellationToken cancellationToken)
    {
        var data = await projectTriggerManagementService.UpdateAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new UpdateProjectTriggerResponse { Data = data };
    }
}
