using Squid.Core.Services.Machines.Upgrade;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Handlers.RequestHandlers.Machines;

public sealed class WaitMachineUpgradeRequestHandler(IMachineUpgradeWaiter waiter) : IRequestHandler<WaitMachineUpgradeRequest, WaitMachineUpgradeResponse>
{
    public async Task<WaitMachineUpgradeResponse> Handle(IReceiveContext<WaitMachineUpgradeRequest> context, CancellationToken cancellationToken) => new() { Data = await waiter.WaitAsync(context.Message, cancellationToken).ConfigureAwait(false) };
}
