using Squid.Core.Services.Apps;
using Squid.Message.Requests.Apps;

namespace Squid.Core.Handlers.RequestHandlers.Apps;

public class GetKeptFilesOfDeletedAppsRequestHandler(IAppKeptFilesService keptFiles) : IRequestHandler<GetKeptFilesOfDeletedAppsRequest, GetKeptFilesOfDeletedAppsResponse>
{
    public async Task<GetKeptFilesOfDeletedAppsResponse> Handle(IReceiveContext<GetKeptFilesOfDeletedAppsRequest> context, CancellationToken cancellationToken)
    {
        var data = await keptFiles.GetOfDeletedAppsAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message, cancellationToken).ConfigureAwait(false);

        return new GetKeptFilesOfDeletedAppsResponse { Data = data };
    }
}
