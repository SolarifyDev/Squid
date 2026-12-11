using Squid.Core.Services.Teams;
using Squid.Message.Requests.Teams;

namespace Squid.Core.Handlers.RequestHandlers.Teams;

public class ListTeamsRequestHandler(ITeamService teamService) : IRequestHandler<ListTeamsRequest, ListTeamsResponse>
{
    public async Task<ListTeamsResponse> Handle(IReceiveContext<ListTeamsRequest> context, CancellationToken cancellationToken)
    {
        var page = await teamService.ListAsync(context.Message.SpaceId, context.Message, cancellationToken).ConfigureAwait(false);

        return new ListTeamsResponse { Data = page };
    }
}
