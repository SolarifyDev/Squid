using Squid.Core.Services.Deployments.ProjectGroup;
using Squid.Message.Requests.Deployments.ProjectGroup;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.ProjectGroup;

public class GetProjectGroupRequestHandler(IProjectGroupService projectGroupService) : IRequestHandler<GetProjectGroupRequest, GetProjectGroupResponse>
{
    public async Task<GetProjectGroupResponse> Handle(IReceiveContext<GetProjectGroupRequest> context, CancellationToken cancellationToken)
    {
        return await projectGroupService.GetProjectGroupAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
