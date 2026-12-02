using Squid.Core.Services.Deployments.ProjectGroup;
using Squid.Message.Requests.Deployments.ProjectGroup;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.ProjectGroup;

public class ListProjectGroupsRequestHandler(IProjectGroupService projectGroupService) : IRequestHandler<ListProjectGroupsRequest, ListProjectGroupsResponse>
{
    public async Task<ListProjectGroupsResponse> Handle(IReceiveContext<ListProjectGroupsRequest> context, CancellationToken cancellationToken)
    {
        return await projectGroupService.ListProjectGroupsAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
