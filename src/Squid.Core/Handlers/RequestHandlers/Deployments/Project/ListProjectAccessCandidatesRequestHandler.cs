using Squid.Core.Services.Authorization;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Project;

public class ListProjectAccessCandidatesRequestHandler(IProjectPeopleService people) : IRequestHandler<ListProjectAccessCandidatesRequest, ListProjectAccessCandidatesResponse>
{
    public async Task<ListProjectAccessCandidatesResponse> Handle(IReceiveContext<ListProjectAccessCandidatesRequest> context, CancellationToken cancellationToken)
    {
        var page = await people.ListCandidatesAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ListProjectAccessCandidatesResponse { Data = page };
    }
}
