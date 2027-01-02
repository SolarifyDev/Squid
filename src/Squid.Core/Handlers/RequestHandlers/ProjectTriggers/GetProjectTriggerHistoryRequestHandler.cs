using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Core.Handlers.RequestHandlers.ProjectTriggers;

public class GetProjectTriggerHistoryRequestHandler(IProjectTriggerManagementService projectTriggerManagementService)
    : IRequestHandler<GetProjectTriggerHistoryRequest, GetProjectTriggerHistoryResponse>
{
    public async Task<GetProjectTriggerHistoryResponse> Handle(IReceiveContext<GetProjectTriggerHistoryRequest> context, CancellationToken cancellationToken)
    {
        var data = await projectTriggerManagementService.HistoryAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new GetProjectTriggerHistoryResponse { Data = data };
    }
}
