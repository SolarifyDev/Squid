using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.AiAgents;
using Squid.Message.Response;

namespace Squid.Message.Commands.AiAgents;

/// <summary>
/// Sets what AI agents may do in the request's space (X-Space-Id): both values, replacing the server defaults for that space. Only a system
/// administrator may (SpaceEdit is system-level), and only a person: an AI agent must never widen its own access.
/// </summary>
[RequiresPermission(Permission.SpaceEdit)]
[SpaceLevelResource("changes a space-wide setting outside any project or environment")]
[MessageSummary("Set what AI agents may do in a space.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class UpdateSpaceAgentPolicyCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public AgentAccess AgentAccess { get; set; }

    public MediumRiskMode MediumRiskMode { get; set; }
}

public class UpdateSpaceAgentPolicyResponse : SquidResponse<SpaceAgentPolicyDto>
{
}
