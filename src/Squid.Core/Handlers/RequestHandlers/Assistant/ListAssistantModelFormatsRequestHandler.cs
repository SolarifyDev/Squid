using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Requests.Assistant;

namespace Squid.Core.Handlers.RequestHandlers.Assistant;

public class ListAssistantModelFormatsRequestHandler(IAssistantModelSettingsService service) : IRequestHandler<ListAssistantModelFormatsRequest, ListAssistantModelFormatsResponse>
{
    public Task<ListAssistantModelFormatsResponse> Handle(IReceiveContext<ListAssistantModelFormatsRequest> context, CancellationToken cancellationToken)
    {
        return Task.FromResult(new ListAssistantModelFormatsResponse { Data = service.DescribeFormatPage(context.Message) });
    }
}
