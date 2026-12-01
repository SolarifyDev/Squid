using Squid.Core.Services.Deployments.Environments;
using Squid.Message.Requests.Deployments.Environment;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Environment;

public class ListEnvironmentsRequestHandler(IEnvironmentService environmentService) : IRequestHandler<ListEnvironmentsRequest, ListEnvironmentsResponse>
{
    public async Task<ListEnvironmentsResponse> Handle(IReceiveContext<ListEnvironmentsRequest> context, CancellationToken cancellationToken)
    {
        return await environmentService.ListEnvironmentsAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
