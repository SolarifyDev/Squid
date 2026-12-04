using Squid.Core.Services.Deployments.ActionTypes;
using Squid.Message.Requests.Deployments.ActionTypes;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.ActionTypes;

public class ListActionTypesRequestHandler(IActionTypeService actionTypes) : IRequestHandler<ListActionTypesRequest, ListActionTypesResponse>
{
    public Task<ListActionTypesResponse> Handle(IReceiveContext<ListActionTypesRequest> context, CancellationToken cancellationToken) => Task.FromResult(new ListActionTypesResponse { Data = actionTypes.List(context.Message.Category, context.Message.TargetKind) });
}
