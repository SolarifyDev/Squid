using Squid.Core.Services.Authorization;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Project;

public class GetAvailableProjectRolesRequestHandler(IAvailableProjectRolesService availableRoles) : IRequestHandler<GetAvailableProjectRolesRequest, GetAvailableProjectRolesResponse>
{
    public async Task<GetAvailableProjectRolesResponse> Handle(IReceiveContext<GetAvailableProjectRolesRequest> context, CancellationToken cancellationToken)
    {
        var roles = await availableRoles.ListAsync(context.Message.ProjectId, cancellationToken).ConfigureAwait(false);

        return new GetAvailableProjectRolesResponse { Data = new GetAvailableProjectRolesResponseData { Roles = roles } };
    }
}
