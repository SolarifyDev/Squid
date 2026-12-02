using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Message.Requests.Deployments.ExternalFeed;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.ExternalFeed;

public class ExternalFeedListRequestHandler(IExternalFeedService externalFeedService) : IRequestHandler<ExternalFeedListRequest, ExternalFeedListResponse>
{
    public async Task<ExternalFeedListResponse> Handle(IReceiveContext<ExternalFeedListRequest> context, CancellationToken cancellationToken)
    {
        return await externalFeedService.ListExternalFeedsAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
