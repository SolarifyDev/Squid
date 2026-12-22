using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Requests.Assistant;

namespace Squid.Core.Handlers.RequestHandlers.Assistant;

public class GetAssistantAvailabilityRequestHandler(IAssistantAvailabilityService availability) : IRequestHandler<GetAssistantAvailabilityRequest, GetAssistantAvailabilityResponse>
{
    public async Task<GetAssistantAvailabilityResponse> Handle(IReceiveContext<GetAssistantAvailabilityRequest> context, CancellationToken cancellationToken)
    {
        var current = await availability.GetAsync(cancellationToken).ConfigureAwait(false);

        return new GetAssistantAvailabilityResponse { Data = current };
    }
}
