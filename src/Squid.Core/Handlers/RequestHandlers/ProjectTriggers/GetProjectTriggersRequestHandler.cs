using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Core.Handlers.RequestHandlers.ProjectTriggers;

public class GetProjectTriggersRequestHandler(IProjectTriggerManagementService projectTriggerManagementService)
    : IRequestHandler<GetProjectTriggersRequest, GetProjectTriggersResponse>
{
    public async Task<GetProjectTriggersResponse> Handle(IReceiveContext<GetProjectTriggersRequest> context, CancellationToken cancellationToken)
    {
        var data = await projectTriggerManagementService.ListAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new GetProjectTriggersResponse { Data = data };
    }
}
