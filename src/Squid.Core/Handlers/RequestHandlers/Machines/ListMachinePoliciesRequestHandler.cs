using Squid.Core.Services.Machines;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Handlers.RequestHandlers.Machines;

public class ListMachinePoliciesRequestHandler(IMachinePolicyService service) : IRequestHandler<ListMachinePoliciesRequest, ListMachinePoliciesResponse>
{
    public async Task<ListMachinePoliciesResponse> Handle(IReceiveContext<ListMachinePoliciesRequest> context, CancellationToken cancellationToken)
    {
        return await service.ListAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
