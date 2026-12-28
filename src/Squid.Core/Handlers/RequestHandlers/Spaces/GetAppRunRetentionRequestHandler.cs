using Squid.Core.Services.Apps.Setups;
using Squid.Message.Requests.Spaces;

namespace Squid.Core.Handlers.RequestHandlers.Spaces;

public class GetAppRunRetentionRequestHandler(IAppRunRetentionService retention) : IRequestHandler<GetAppRunRetentionRequest, GetAppRunRetentionResponse>
{
    public async Task<GetAppRunRetentionResponse> Handle(IReceiveContext<GetAppRunRetentionRequest> context, CancellationToken cancellationToken)
    {
        var policy = await retention.GetAsync(context.Message.SpaceId, cancellationToken).ConfigureAwait(false);

        return new GetAppRunRetentionResponse { Data = policy };
    }
}
