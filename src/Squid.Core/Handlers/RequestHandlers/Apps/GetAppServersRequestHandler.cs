using Squid.Core.Services.Apps;
using Squid.Message.Requests.Apps;

namespace Squid.Core.Handlers.RequestHandlers.Apps;

public class GetAppServersRequestHandler(IAppQueryService apps) : IRequestHandler<GetAppServersRequest, GetAppServersResponse>
{
    public async Task<GetAppServersResponse> Handle(IReceiveContext<GetAppServersRequest> context, CancellationToken cancellationToken)
    {
        var data = await apps.GetServersAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message, cancellationToken).ConfigureAwait(false);

        return new GetAppServersResponse { Data = data };
    }
}
