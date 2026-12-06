using Squid.Core.Services.Deployments.Environments;
using Squid.Message.Requests.Deployments.Environment;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Environment;

public class GetEnvironmentRequestHandler(IEnvironmentService environmentService) : IRequestHandler<GetEnvironmentRequest, GetEnvironmentResponse>
{
    public async Task<GetEnvironmentResponse> Handle(IReceiveContext<GetEnvironmentRequest> context, CancellationToken cancellationToken)
    {
        return await environmentService.GetEnvironmentAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
