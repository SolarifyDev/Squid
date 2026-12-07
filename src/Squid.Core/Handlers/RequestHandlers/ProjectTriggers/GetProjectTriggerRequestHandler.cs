using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Core.Handlers.RequestHandlers.ProjectTriggers;

public class GetProjectTriggerRequestHandler(IProjectTriggerManagementService projectTriggerManagementService)
    : IRequestHandler<GetProjectTriggerRequest, GetProjectTriggerResponse>
{
    public async Task<GetProjectTriggerResponse> Handle(IReceiveContext<GetProjectTriggerRequest> context, CancellationToken cancellationToken)
    {
        var data = await projectTriggerManagementService.DetailAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new GetProjectTriggerResponse { Data = data };
    }
}
