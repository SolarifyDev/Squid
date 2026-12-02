using Squid.Core.Services.Deployments.Release;
using Squid.Message.Requests.Deployments.Release;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Release;

public class ListReleasesRequestHandler(IReleaseService releaseService) : IRequestHandler<ListReleasesRequest, ListReleasesResponse>
{
    public async Task<ListReleasesResponse> Handle(IReceiveContext<ListReleasesRequest> context, CancellationToken cancellationToken)
    {
        return new ListReleasesResponse { Data = await releaseService.ListReleasesAsync(context.Message, cancellationToken).ConfigureAwait(false) };
    }
}
