using Squid.Core.Services.Assistant.Runners;
using Squid.Message.Requests.Assistant;

namespace Squid.Core.Handlers.RequestHandlers.Assistant;

public class ListAssistantRunnersRequestHandler(IAssistantRunnerService runners) : IRequestHandler<ListAssistantRunnersRequest, ListAssistantRunnersResponse>
{
    public async Task<ListAssistantRunnersResponse> Handle(IReceiveContext<ListAssistantRunnersRequest> context, CancellationToken cancellationToken)
    {
        var page = await runners.ListAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ListAssistantRunnersResponse { Data = page };
    }
}
