using Squid.Core.Services.Apps;
using Squid.Message.Requests.Apps;

namespace Squid.Core.Handlers.RequestHandlers.Apps;

public class GetAppsRequestHandler(IAppQueryService apps) : IRequestHandler<GetAppsRequest, GetAppsResponse>
{
    public async Task<GetAppsResponse> Handle(IReceiveContext<GetAppsRequest> context, CancellationToken cancellationToken)
    {
        var data = await apps.GetAppsAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message, cancellationToken).ConfigureAwait(false);

        return new GetAppsResponse { Data = data };
    }
}
