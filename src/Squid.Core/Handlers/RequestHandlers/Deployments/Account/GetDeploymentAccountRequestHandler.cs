using Squid.Core.Services.Deployments.Account;
using Squid.Message.Requests.Deployments.Account;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Account;

public class GetDeploymentAccountRequestHandler(IDeploymentAccountService service) : IRequestHandler<GetDeploymentAccountRequest, GetDeploymentAccountResponse>
{
    public async Task<GetDeploymentAccountResponse> Handle(IReceiveContext<GetDeploymentAccountRequest> context, CancellationToken cancellationToken)
    {
        return await service.GetAccountAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
