using Squid.Core.Services.Deployments.Process;
using Squid.Message.Requests.Deployments.Process;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Process;

public class ListDeploymentProcessesRequestHandler(IDeploymentProcessService deploymentProcessService) : IRequestHandler<ListDeploymentProcessesRequest, ListDeploymentProcessesResponse>
{
    public async Task<ListDeploymentProcessesResponse> Handle(IReceiveContext<ListDeploymentProcessesRequest> context, CancellationToken cancellationToken)
    {
        return await deploymentProcessService.ListDeploymentProcessesAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
