using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Handlers.CommandHandlers.ProjectTriggers;

public class DeleteProjectTriggerCommandHandler(IProjectTriggerManagementService projectTriggerManagementService)
    : ICommandHandler<DeleteProjectTriggerCommand, DeleteProjectTriggerResponse>
{
    public async Task<DeleteProjectTriggerResponse> Handle(IReceiveContext<DeleteProjectTriggerCommand> context, CancellationToken cancellationToken)
    {
        var data = await projectTriggerManagementService.DeleteAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new DeleteProjectTriggerResponse { Data = data };
    }
}
