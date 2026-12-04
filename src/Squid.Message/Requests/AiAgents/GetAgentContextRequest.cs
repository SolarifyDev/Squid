using Squid.Message.Attributes;
using Squid.Message.Models.AiAgents;
using Squid.Message.Response;

namespace Squid.Message.Requests.AiAgents;

/// <summary>What an AI agent works with: the contract and server it talks to, who it calls as, and the spaces it can use with their agent policies. Any signed-in caller, in no particular space.</summary>
[MessageSummary("Get the server, caller and spaces an AI agent works with.")]
public class GetAgentContextRequest : IRequest
{
}

public class GetAgentContextResponse : SquidResponse<AgentContextDto>
{
}
