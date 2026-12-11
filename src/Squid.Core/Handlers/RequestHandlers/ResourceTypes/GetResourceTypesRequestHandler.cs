using Squid.Core.Services.ResourceTypes;
using Squid.Message.Requests.ResourceTypes;

namespace Squid.Core.Handlers.RequestHandlers.ResourceTypes;

public class GetResourceTypesRequestHandler(IResourceTypeService resourceTypes) : IRequestHandler<GetResourceTypesRequest, GetResourceTypesResponse>
{
    public Task<GetResourceTypesResponse> Handle(IReceiveContext<GetResourceTypesRequest> context, CancellationToken cancellationToken) => Task.FromResult(new GetResourceTypesResponse { Data = resourceTypes.Get(context.Message.Kind, context.Message.Type) });
}
