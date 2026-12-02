using Squid.Core.Services.Authorization;
using Squid.Message.Requests.Authorization;

namespace Squid.Core.Handlers.RequestHandlers.Authorization;

public class ListPermissionsRequestHandler(IUserRoleService userRoleService) : IRequestHandler<ListPermissionsRequest, ListPermissionsResponse>
{
    public Task<ListPermissionsResponse> Handle(IReceiveContext<ListPermissionsRequest> context, CancellationToken cancellationToken) => Task.FromResult(new ListPermissionsResponse { Data = userRoleService.ListPermissions(context.Message) });
}
