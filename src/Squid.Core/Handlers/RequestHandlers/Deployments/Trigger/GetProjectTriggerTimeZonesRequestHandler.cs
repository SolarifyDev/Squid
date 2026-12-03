using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Trigger;

public class GetProjectTriggerTimeZonesRequestHandler(IProjectTriggerManagementService triggers)
    : IRequestHandler<GetProjectTriggerTimeZonesRequest, GetProjectTriggerTimeZonesResponse>
{
    public async Task<GetProjectTriggerTimeZonesResponse> Handle(IReceiveContext<GetProjectTriggerTimeZonesRequest> context, CancellationToken cancellationToken)
    {
        return new GetProjectTriggerTimeZonesResponse
        {
            Data = await triggers.TimeZonesAsync(context.Message, cancellationToken).ConfigureAwait(false)
        };
    }
}
