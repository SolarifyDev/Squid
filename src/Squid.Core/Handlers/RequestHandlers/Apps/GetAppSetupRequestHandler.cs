using Squid.Core.Services.Apps.Setups;
using Squid.Message.Requests.Apps;

namespace Squid.Core.Handlers.RequestHandlers.Apps;

public class GetAppSetupRequestHandler(IAppSetupService setups) : IRequestHandler<GetAppSetupRequest, GetAppSetupResponse>
{
    public async Task<GetAppSetupResponse> Handle(IReceiveContext<GetAppSetupRequest> context, CancellationToken cancellationToken)
    {
        var data = await setups.GetAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message.SetupId, cancellationToken).ConfigureAwait(false);

        return new GetAppSetupResponse { Data = data };
    }
}
