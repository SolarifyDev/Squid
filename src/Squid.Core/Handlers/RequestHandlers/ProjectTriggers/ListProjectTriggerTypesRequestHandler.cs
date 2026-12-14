using Squid.Core.Services.ProjectTriggers.Catalog;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Core.Handlers.RequestHandlers.ProjectTriggers;

public sealed class ListProjectTriggerTypesRequestHandler(IProjectTriggerTypeCatalogService catalog)
    : IRequestHandler<ListProjectTriggerTypesRequest, ListProjectTriggerTypesResponse>
{
    public Task<ListProjectTriggerTypesResponse> Handle(IReceiveContext<ListProjectTriggerTypesRequest> context, CancellationToken cancellationToken)
        => Task.FromResult(new ListProjectTriggerTypesResponse { Data = catalog.List(context.Message) });
}
