using Squid.Core.Services.Authorization;
using Squid.Message.Requests.Authorization;

namespace Squid.Core.Handlers.RequestHandlers.Authorization;

public class ListUserRolesRequestHandler(IUserRoleService userRoleService) : IRequestHandler<ListUserRolesRequest, ListUserRolesResponse>
{
    public async Task<ListUserRolesResponse> Handle(IReceiveContext<ListUserRolesRequest> context, CancellationToken cancellationToken)
    {
        var page = await userRoleService.ListAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ListUserRolesResponse { Data = page };
    }
}
