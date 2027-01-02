using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Core.Handlers.RequestHandlers.ProjectTriggers;

public class GetProjectTriggerTypesRequestHandler(IProjectTriggerManagementService projectTriggerManagementService)
    : IRequestHandler<GetProjectTriggerTypesRequest, GetProjectTriggerTypesResponse>
{
    public async Task<GetProjectTriggerTypesResponse> Handle(IReceiveContext<GetProjectTriggerTypesRequest> context, CancellationToken cancellationToken)
    {
        var data = await projectTriggerManagementService.TypesAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new GetProjectTriggerTypesResponse { Data = data };
    }
}
