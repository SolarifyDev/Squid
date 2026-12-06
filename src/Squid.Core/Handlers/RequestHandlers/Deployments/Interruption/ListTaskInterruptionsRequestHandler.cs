using Squid.Core.Services.Deployments.Interruptions;
using Squid.Message.Requests.Deployments.Interruption;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Interruption;

public class ListTaskInterruptionsRequestHandler(IDeploymentInterruptionService interruptionService) : IRequestHandler<ListTaskInterruptionsRequest, ListTaskInterruptionsResponse>
{
    public async Task<ListTaskInterruptionsResponse> Handle(IReceiveContext<ListTaskInterruptionsRequest> context, CancellationToken cancellationToken)
    {
        return new ListTaskInterruptionsResponse { Data = await interruptionService.ListPendingInterruptionsAsync(context.Message, cancellationToken).ConfigureAwait(false) };
    }
}
