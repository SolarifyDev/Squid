using Squid.Core.Services.Deployments.Process.Step;
using Squid.Message.Requests.Deployments.Process.Step;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Process.Step;

public class ListDeploymentStepsRequestHandler(IDeploymentStepService stepService) : IRequestHandler<ListDeploymentStepsRequest, ListDeploymentStepsResponse>
{
    public async Task<ListDeploymentStepsResponse> Handle(IReceiveContext<ListDeploymentStepsRequest> context, CancellationToken cancellationToken)
    {
        return await stepService.ListDeploymentStepsAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
