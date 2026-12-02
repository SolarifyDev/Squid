using Squid.Core.Services.Deployments.Variables;
using Squid.Message.Requests.Deployments.Variable;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Variable;

public class ListVariableSetsRequestHandler(IVariableService variableService) : IRequestHandler<ListVariableSetsRequest, ListVariableSetsResponse>
{
    public async Task<ListVariableSetsResponse> Handle(IReceiveContext<ListVariableSetsRequest> context, CancellationToken cancellationToken)
    {
        return await variableService.ListVariableSetsAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
