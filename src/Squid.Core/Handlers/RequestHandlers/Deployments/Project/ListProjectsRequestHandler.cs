using Squid.Core.Services.Deployments.Project;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Project;

public class ListProjectsRequestHandler(IProjectService projectService) : IRequestHandler<ListProjectsRequest, ListProjectsResponse>
{
    public async Task<ListProjectsResponse> Handle(IReceiveContext<ListProjectsRequest> context, CancellationToken cancellationToken)
    {
        return await projectService.ListProjectsAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
