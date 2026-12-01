using Squid.Core.Services.Authorization;
using Squid.Message.Requests.Authorization;

namespace Squid.Core.Handlers.RequestHandlers.Authorization;

public class ListTeamRoleAssignmentsRequestHandler(IUserRoleService userRoleService) : IRequestHandler<ListTeamRoleAssignmentsRequest, ListTeamRoleAssignmentsResponse>
{
    public async Task<ListTeamRoleAssignmentsResponse> Handle(IReceiveContext<ListTeamRoleAssignmentsRequest> context, CancellationToken cancellationToken)
    {
        var page = await userRoleService.ListTeamRoleAssignmentsAsync(context.Message.TeamId, context.Message, cancellationToken).ConfigureAwait(false);

        return new ListTeamRoleAssignmentsResponse { Data = page };
    }
}
