using Squid.Core.Services.Authorization;
using Squid.Message.Requests.Deployments.Project;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Project;

public class GetProjectAccessRequestHandler(IProjectAccessService projectAccess) : IRequestHandler<GetProjectAccessRequest, GetProjectAccessResponse>
{
    public async Task<GetProjectAccessResponse> Handle(IReceiveContext<GetProjectAccessRequest> context, CancellationToken cancellationToken)
    {
        return new GetProjectAccessResponse { Data = await projectAccess.GetAsync(context.Message.ProjectId, cancellationToken).ConfigureAwait(false) };
    }
}
