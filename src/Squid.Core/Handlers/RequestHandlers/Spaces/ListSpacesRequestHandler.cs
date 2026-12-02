using Squid.Core.Services.Spaces;
using Squid.Message.Requests.Spaces;

namespace Squid.Core.Handlers.RequestHandlers.Spaces;

public class ListSpacesRequestHandler(ISpaceService spaceService) : IRequestHandler<ListSpacesRequest, ListSpacesResponse>
{
    public async Task<ListSpacesResponse> Handle(IReceiveContext<ListSpacesRequest> context, CancellationToken cancellationToken)
    {
        var page = await spaceService.ListAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ListSpacesResponse { Data = page };
    }
}
