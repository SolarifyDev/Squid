using Squid.Core.Services.Deployments.Account;
using Squid.Message.Requests.Deployments.Account;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Account;

public class ListDeploymentAccountsRequestHandler(IDeploymentAccountService service) : IRequestHandler<ListDeploymentAccountsRequest, ListDeploymentAccountsResponse>
{
    public async Task<ListDeploymentAccountsResponse> Handle(IReceiveContext<ListDeploymentAccountsRequest> context, CancellationToken cancellationToken)
    {
        return await service.ListAccountsAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
