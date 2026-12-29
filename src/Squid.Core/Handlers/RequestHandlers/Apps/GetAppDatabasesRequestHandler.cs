using Squid.Core.Services.Publishing.Databases;
using Squid.Message.Requests.Apps;

namespace Squid.Core.Handlers.RequestHandlers.Apps;

public class GetAppDatabasesRequestHandler(IAppDatabaseService databases) : IRequestHandler<GetAppDatabasesRequest, GetAppDatabasesResponse>
{
    public async Task<GetAppDatabasesResponse> Handle(IReceiveContext<GetAppDatabasesRequest> context, CancellationToken cancellationToken)
    {
        var data = await databases.GetAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message.ProjectId, cancellationToken).ConfigureAwait(false);

        return new GetAppDatabasesResponse { Data = data };
    }
}
