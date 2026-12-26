using Squid.Core.Services.Authorization;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Project;

public class GetMyProjectPermissionsRequestHandler(IMyProjectPermissionsService permissions) : IRequestHandler<GetMyProjectPermissionsRequest, GetMyProjectPermissionsResponse>
{
    public async Task<GetMyProjectPermissionsResponse> Handle(IReceiveContext<GetMyProjectPermissionsRequest> context, CancellationToken cancellationToken)
    {
        return new GetMyProjectPermissionsResponse { Data = await permissions.GetAsync(context.Message.ProjectId, cancellationToken).ConfigureAwait(false) };
    }
}
