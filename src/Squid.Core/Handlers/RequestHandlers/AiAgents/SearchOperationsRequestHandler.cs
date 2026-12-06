using Squid.Core.Services.AiAgents.Contract;
using Squid.Message.Requests.AiAgents;

namespace Squid.Core.Handlers.RequestHandlers.AiAgents;

public class SearchOperationsRequestHandler(IAgentOperationService operations) : IRequestHandler<SearchOperationsRequest, SearchOperationsResponse>
{
    public async Task<SearchOperationsResponse> Handle(IReceiveContext<SearchOperationsRequest> context, CancellationToken cancellationToken)
    {
        var page = await operations.SearchAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new SearchOperationsResponse { Data = page };
    }
}
