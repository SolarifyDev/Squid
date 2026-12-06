using Squid.Core.Services.Machines;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Handlers.RequestHandlers.Machines;

public class ListMachinesRequestHandler(IMachineService machineService) : IRequestHandler<ListMachinesRequest, ListMachinesResponse>
{
    public async Task<ListMachinesResponse> Handle(IReceiveContext<ListMachinesRequest> context, CancellationToken cancellationToken)
    {
        return await machineService.ListMachinesAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
