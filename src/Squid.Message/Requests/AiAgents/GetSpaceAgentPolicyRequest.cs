using Squid.Message.Attributes;
using Squid.Message.Models.AiAgents;
using Squid.Message.Response;

namespace Squid.Message.Requests.AiAgents;

/// <summary>What AI agents may do in the request's space (X-Space-Id). Any signed-in member of the space may read it, AI agents included, so they can tell what they are allowed before they try.</summary>
[MessageSummary("Get what AI agents may do in a space.")]
public class GetSpaceAgentPolicyRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class GetSpaceAgentPolicyResponse : SquidResponse<SpaceAgentPolicyDto>
{
}
