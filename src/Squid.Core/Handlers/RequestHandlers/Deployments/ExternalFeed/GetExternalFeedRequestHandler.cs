using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Message.Requests.Deployments.ExternalFeed;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.ExternalFeed;

public class GetExternalFeedRequestHandler(IExternalFeedService externalFeedService) : IRequestHandler<GetExternalFeedRequest, GetExternalFeedResponse>
{
    public async Task<GetExternalFeedResponse> Handle(IReceiveContext<GetExternalFeedRequest> context, CancellationToken cancellationToken)
    {
        return await externalFeedService.GetExternalFeedAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
