using Squid.Core.Services.Authorization;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Project;

public class ListProjectRolesRequestHandler(IProjectRoleService projectRoles) : IRequestHandler<ListProjectRolesRequest, ListProjectRolesResponse>
{
    public async Task<ListProjectRolesResponse> Handle(IReceiveContext<ListProjectRolesRequest> context, CancellationToken cancellationToken)
    {
        var page = await projectRoles.ListAsync(context.Message.ProjectId, context.Message, cancellationToken).ConfigureAwait(false);

        return new ListProjectRolesResponse { Data = page };
    }
}
