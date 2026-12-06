using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.ServerTask;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.ServerTask;

public class WaitServerTaskProgressRequestHandler : IRequestHandler<WaitServerTaskProgressRequest, WaitServerTaskProgressResponse>
{
    private readonly IServerTaskProgressWaiter _waiter;

    public WaitServerTaskProgressRequestHandler(IServerTaskProgressWaiter waiter)
    {
        _waiter = waiter;
    }

    public async Task<WaitServerTaskProgressResponse> Handle(IReceiveContext<WaitServerTaskProgressRequest> context, CancellationToken cancellationToken)
    {
        return new WaitServerTaskProgressResponse { Data = await _waiter.WaitAsync(context.Message, cancellationToken).ConfigureAwait(false) };
    }
}
