using Squid.Core.Services.Teams;
using Squid.Message.Requests.Teams;

namespace Squid.Core.Handlers.RequestHandlers.Teams;

public class ListTeamMembersRequestHandler(ITeamService teamService) : IRequestHandler<ListTeamMembersRequest, ListTeamMembersResponse>
{
    public async Task<ListTeamMembersResponse> Handle(IReceiveContext<ListTeamMembersRequest> context, CancellationToken cancellationToken)
    {
        var page = await teamService.ListMembersAsync(context.Message.TeamId, context.Message, cancellationToken).ConfigureAwait(false);

        return new ListTeamMembersResponse { Data = page };
    }
}
