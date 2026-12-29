using Squid.Core.Services.Apps;
using Squid.Message.Requests.Apps;

namespace Squid.Core.Handlers.RequestHandlers.Apps;

public class GetAppKeptFilesStateRequestHandler(IAppKeptFilesService keptFiles) : IRequestHandler<GetAppKeptFilesStateRequest, GetAppKeptFilesStateResponse>
{
    public async Task<GetAppKeptFilesStateResponse> Handle(IReceiveContext<GetAppKeptFilesStateRequest> context, CancellationToken cancellationToken)
    {
        var data = await keptFiles.LookAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message.ProjectId, context.Message.KeptFilesId, cancellationToken).ConfigureAwait(false);

        return new GetAppKeptFilesStateResponse { Data = data };
    }
}
