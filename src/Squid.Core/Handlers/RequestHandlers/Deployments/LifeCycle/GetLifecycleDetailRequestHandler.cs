using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Message.Requests.Deployments.LifeCycle;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.LifeCycle;

public class GetLifecycleDetailRequestHandler(ILifeCycleService lifeCycleService) : IRequestHandler<GetLifecycleDetailRequest, GetLifecycleDetailResponse>
{
    public async Task<GetLifecycleDetailResponse> Handle(IReceiveContext<GetLifecycleDetailRequest> context, CancellationToken cancellationToken)
    {
        return await lifeCycleService.GetLifecycleDetailAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
