using Squid.Core.Services.Apps;
using Squid.Message.Requests.Apps;

namespace Squid.Core.Handlers.RequestHandlers.Apps;

public class GetAppRequestHandler(IAppQueryService apps) : IRequestHandler<GetAppRequest, GetAppResponse>
{
    public async Task<GetAppResponse> Handle(IReceiveContext<GetAppRequest> context, CancellationToken cancellationToken)
    {
        var data = await apps.GetAppAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message.ProjectId, cancellationToken).ConfigureAwait(false);

        return new GetAppResponse { Data = data };
    }
}
