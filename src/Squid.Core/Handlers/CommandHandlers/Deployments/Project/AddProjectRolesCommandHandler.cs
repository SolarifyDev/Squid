using Squid.Core.Services.Authorization;
using Squid.Message.Commands.Deployments.Project;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Project;

public class AddProjectRolesCommandHandler(IProjectRoleService projectRoles) : ICommandHandler<AddProjectRolesCommand, AddProjectRolesResponse>
{
    public async Task<AddProjectRolesResponse> Handle(IReceiveContext<AddProjectRolesCommand> context, CancellationToken cancellationToken)
    {
        var given = await projectRoles.AddAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new AddProjectRolesResponse { Data = new AddProjectRolesResponseData { Roles = given } };
    }
}
