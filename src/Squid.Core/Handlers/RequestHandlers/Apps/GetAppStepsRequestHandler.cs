using Squid.Core.Services.Apps;
using Squid.Message.Requests.Apps;

namespace Squid.Core.Handlers.RequestHandlers.Apps;

public class GetAppStepsRequestHandler(IAppStepsService steps) : IRequestHandler<GetAppStepsRequest, GetAppStepsResponse>
{
    public async Task<GetAppStepsResponse> Handle(IReceiveContext<GetAppStepsRequest> context, CancellationToken cancellationToken)
    {
        var data = await steps.GetAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message.ProjectId, cancellationToken).ConfigureAwait(false);

        return new GetAppStepsResponse { Data = data };
    }
}
