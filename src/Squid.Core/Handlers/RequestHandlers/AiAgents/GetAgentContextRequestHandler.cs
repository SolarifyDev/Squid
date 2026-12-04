using Squid.Core.Services.AiAgents.Contract;
using Squid.Message.Requests.AiAgents;

namespace Squid.Core.Handlers.RequestHandlers.AiAgents;

public class GetAgentContextRequestHandler(IAgentContextService agentContext) : IRequestHandler<GetAgentContextRequest, GetAgentContextResponse>
{
    public async Task<GetAgentContextResponse> Handle(IReceiveContext<GetAgentContextRequest> context, CancellationToken cancellationToken)
    {
        var described = await agentContext.GetAsync(cancellationToken).ConfigureAwait(false);

        return new GetAgentContextResponse { Data = described };
    }
}
