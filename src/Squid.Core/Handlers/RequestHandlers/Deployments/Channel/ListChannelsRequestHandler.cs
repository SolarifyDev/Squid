using Squid.Core.Services.Deployments.Channels;
using Squid.Message.Requests.Deployments.Channel;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Channel;

public class ListChannelsRequestHandler(IChannelService channelService) : IRequestHandler<ListChannelsRequest, ListChannelsResponse>
{
    public async Task<ListChannelsResponse> Handle(IReceiveContext<ListChannelsRequest> context, CancellationToken cancellationToken)
    {
        return await channelService.ListChannelsAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
