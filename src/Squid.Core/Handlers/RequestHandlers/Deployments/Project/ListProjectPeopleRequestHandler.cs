using Squid.Core.Services.Authorization;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Project;

public class ListProjectPeopleRequestHandler(IProjectPeopleService people) : IRequestHandler<ListProjectPeopleRequest, ListProjectPeopleResponse>
{
    public async Task<ListProjectPeopleResponse> Handle(IReceiveContext<ListProjectPeopleRequest> context, CancellationToken cancellationToken)
    {
        var page = await people.ListAsync(context.Message.ProjectId, context.Message, cancellationToken).ConfigureAwait(false);

        return new ListProjectPeopleResponse { Data = page };
    }
}
