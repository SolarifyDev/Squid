using Squid.Core.Services.ProjectTriggers.Catalog;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Core.Handlers.RequestHandlers.ProjectTriggers;

public sealed class GetProjectTriggerTypeRequestHandler(IProjectTriggerTypeCatalogService catalog)
    : IRequestHandler<GetProjectTriggerTypeRequest, GetProjectTriggerTypeResponse>
{
    public Task<GetProjectTriggerTypeResponse> Handle(IReceiveContext<GetProjectTriggerTypeRequest> context, CancellationToken cancellationToken)
        => Task.FromResult(new GetProjectTriggerTypeResponse { Data = catalog.Get(context.Message.TriggerType, context.Message.ActionType) });
}
