using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Requests.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Trigger;

public class GetProjectTriggersRequestHandler : IRequestHandler<GetProjectTriggersRequest, GetProjectTriggersResponse>
{
    private readonly IProjectTriggerManagementService _projectTriggerManagementService;

    public GetProjectTriggersRequestHandler(IProjectTriggerManagementService projectTriggerManagementService)
    {
        _projectTriggerManagementService = projectTriggerManagementService;
    }

    public async Task<GetProjectTriggersResponse> Handle(IReceiveContext<GetProjectTriggersRequest> context, CancellationToken cancellationToken)
    {
        var data = await _projectTriggerManagementService.ListAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new GetProjectTriggersResponse
        {
            Data = new PagedResult<ProjectTriggerSummaryDto>
            {
                Items = data.Items.ToList(),
                TotalCount = data.Count
            }
        };
    }
}
