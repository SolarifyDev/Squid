using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Requests.Assistant;

namespace Squid.Core.Handlers.RequestHandlers.Assistant;

public class GetAssistantEngineSettingsRequestHandler(IAssistantEngineSettingsService service) : IRequestHandler<GetAssistantEngineSettingsRequest, GetAssistantEngineSettingsResponse>
{
    public async Task<GetAssistantEngineSettingsResponse> Handle(IReceiveContext<GetAssistantEngineSettingsRequest> context, CancellationToken cancellationToken)
    {
        var settings = await service.GetAsync(cancellationToken).ConfigureAwait(false);

        return new GetAssistantEngineSettingsResponse { Data = settings };
    }
}
