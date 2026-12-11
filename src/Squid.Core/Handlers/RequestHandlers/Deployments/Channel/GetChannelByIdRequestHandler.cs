using Squid.Core.Services.Deployments.Channels;
using Squid.Message.Requests.Deployments.Channel;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Channel;

public class GetChannelByIdRequestHandler(IChannelService channelService) : IRequestHandler<GetChannelRequest, GetChannelResponse>
{
    public async Task<GetChannelResponse> Handle(IReceiveContext<GetChannelRequest> context, CancellationToken cancellationToken)
    {
        return await channelService.GetChannelAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
