using Squid.Core.Services.Authorization;
using Squid.Message.Commands.Authorization;

namespace Squid.Core.Handlers.CommandHandlers.Authorization;

public class DeleteTeamRoleAssignmentCommandHandler(IUserRoleService userRoleService) : ICommandHandler<DeleteTeamRoleAssignmentCommand, DeleteTeamRoleAssignmentResponse>
{
    public async Task<DeleteTeamRoleAssignmentResponse> Handle(IReceiveContext<DeleteTeamRoleAssignmentCommand> context, CancellationToken cancellationToken)
    {
        await userRoleService.RemoveTeamRoleAssignmentAsync(context.Message.TeamId, context.Message.ScopedUserRoleId, cancellationToken).ConfigureAwait(false);

        return new DeleteTeamRoleAssignmentResponse();
    }
}
