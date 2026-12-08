using Squid.Core.Services.Deployments.ActionTypes;
using Squid.Message.Requests.Deployments.ActionTypes;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.ActionTypes;

public class GetActionTypeRequestHandler(IActionTypeService actionTypes) : IRequestHandler<GetActionTypeRequest, GetActionTypeResponse>
{
    public Task<GetActionTypeResponse> Handle(IReceiveContext<GetActionTypeRequest> context, CancellationToken cancellationToken) => Task.FromResult(new GetActionTypeResponse { Data = actionTypes.Get(context.Message.Type) });
}
