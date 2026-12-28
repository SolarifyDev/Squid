using Squid.Core.Services.Authorization;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Project;

public class ListProjectAccessChangesRequestHandler(IProjectPeopleService people) : IRequestHandler<ListProjectAccessChangesRequest, ListProjectAccessChangesResponse>
{
    public async Task<ListProjectAccessChangesResponse> Handle(IReceiveContext<ListProjectAccessChangesRequest> context, CancellationToken cancellationToken)
    {
        var page = await people.ListChangesAsync(context.Message.ProjectId, context.Message.Access.Value, context.Message, cancellationToken).ConfigureAwait(false);

        return new ListProjectAccessChangesResponse { Data = page };
    }
}
