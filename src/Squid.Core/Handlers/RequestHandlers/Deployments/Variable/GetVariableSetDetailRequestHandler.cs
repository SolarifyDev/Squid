using Squid.Core.Services.Deployments.Variables;
using Squid.Message.Requests.Deployments.Variable;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Variable;

public class GetVariableSetDetailRequestHandler(IVariableService variableService) : IRequestHandler<GetVariableSetDetailRequest, GetVariableSetDetailResponse>
{
    public async Task<GetVariableSetDetailResponse> Handle(IReceiveContext<GetVariableSetDetailRequest> context, CancellationToken cancellationToken)
    {
        return await variableService.GetVariableSetDetailAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
