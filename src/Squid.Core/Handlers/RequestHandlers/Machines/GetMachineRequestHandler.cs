using Squid.Core.Services.Machines;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Handlers.RequestHandlers.Machines;

public class GetMachineRequestHandler(IMachineService machineService) : IRequestHandler<GetMachineRequest, GetMachineResponse>
{
    public async Task<GetMachineResponse> Handle(IReceiveContext<GetMachineRequest> context, CancellationToken cancellationToken)
    {
        return await machineService.GetMachineAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
