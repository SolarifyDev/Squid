using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Requests.Assistant;

namespace Squid.Core.Handlers.RequestHandlers.Assistant;

public class GetAssistantModelSettingsRequestHandler(IAssistantModelSettingsService service) : IRequestHandler<GetAssistantModelSettingsRequest, GetAssistantModelSettingsResponse>
{
    public async Task<GetAssistantModelSettingsResponse> Handle(IReceiveContext<GetAssistantModelSettingsRequest> context, CancellationToken cancellationToken)
    {
        var settings = await service.GetAsync(cancellationToken).ConfigureAwait(false);

        return new GetAssistantModelSettingsResponse { Data = settings };
    }
}
