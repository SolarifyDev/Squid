using Squid.Core.Services.Publishing.Databases;
using Squid.Message.Requests.Apps;

namespace Squid.Core.Handlers.RequestHandlers.Apps;

public class GetDatabasesOfDeletedAppsRequestHandler(IAppDatabaseService databases) : IRequestHandler<GetDatabasesOfDeletedAppsRequest, GetDatabasesOfDeletedAppsResponse>
{
    public async Task<GetDatabasesOfDeletedAppsResponse> Handle(IReceiveContext<GetDatabasesOfDeletedAppsRequest> context, CancellationToken cancellationToken)
    {
        var data = await databases.GetOfDeletedAppsAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message, cancellationToken).ConfigureAwait(false);

        return new GetDatabasesOfDeletedAppsResponse { Data = data };
    }
}
