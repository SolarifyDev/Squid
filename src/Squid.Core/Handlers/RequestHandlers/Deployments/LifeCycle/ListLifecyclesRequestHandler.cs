using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Message.Requests.Deployments.LifeCycle;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.LifeCycle;

public class ListLifecyclesRequestHandler(ILifeCycleService lifeCycleService) : IRequestHandler<ListLifecyclesRequest, ListLifecyclesResponse>
{
    public async Task<ListLifecyclesResponse> Handle(IReceiveContext<ListLifecyclesRequest> context, CancellationToken cancellationToken)
    {
        return await lifeCycleService.ListLifecyclesAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
