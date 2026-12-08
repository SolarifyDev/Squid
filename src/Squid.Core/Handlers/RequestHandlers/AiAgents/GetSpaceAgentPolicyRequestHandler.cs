using Squid.Core.Services.AiAgents;
using Squid.Message.Requests.AiAgents;

namespace Squid.Core.Handlers.RequestHandlers.AiAgents;

public class GetSpaceAgentPolicyRequestHandler : IRequestHandler<GetSpaceAgentPolicyRequest, GetSpaceAgentPolicyResponse>
{
    private readonly ISpaceAgentPolicyService _policies;

    public GetSpaceAgentPolicyRequestHandler(ISpaceAgentPolicyService policies)
    {
        _policies = policies;
    }

    public async Task<GetSpaceAgentPolicyResponse> Handle(IReceiveContext<GetSpaceAgentPolicyRequest> context, CancellationToken cancellationToken)
    {
        var policy = await _policies.GetAsync(context.Message.SpaceId, cancellationToken).ConfigureAwait(false);

        return new GetSpaceAgentPolicyResponse { Data = policy };
    }
}
