using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Handlers.CommandHandlers.ProjectTriggers;

public class CreateProjectTriggerCommandHandler(IProjectTriggerManagementService projectTriggerManagementService)
    : ICommandHandler<CreateProjectTriggerCommand, CreateProjectTriggerResponse>
{
    public async Task<CreateProjectTriggerResponse> Handle(IReceiveContext<CreateProjectTriggerCommand> context, CancellationToken cancellationToken)
    {
        var data = await projectTriggerManagementService.CreateAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CreateProjectTriggerResponse { Data = data };
    }
}
