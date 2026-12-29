using Squid.Core.Services.Apps;
using Squid.Message.Requests.Apps;

namespace Squid.Core.Handlers.RequestHandlers.Apps;

public class GetAppKeptFilesRequestHandler(IAppKeptFilesService keptFiles) : IRequestHandler<GetAppKeptFilesRequest, GetAppKeptFilesResponse>
{
    public async Task<GetAppKeptFilesResponse> Handle(IReceiveContext<GetAppKeptFilesRequest> context, CancellationToken cancellationToken)
    {
        var data = await keptFiles.GetAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message.ProjectId, cancellationToken).ConfigureAwait(false);

        return new GetAppKeptFilesResponse { Data = data };
    }
}
