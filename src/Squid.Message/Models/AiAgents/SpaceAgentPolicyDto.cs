using Squid.Message.Enums.AiAgents;

namespace Squid.Message.Models.AiAgents;

/// <summary>
/// What AI agents may do in a space, as it applies now: the space's own setting, or the server's default when the space has none
/// (<see cref="IsDefault"/>; <see cref="LastModifiedDate"/> and <see cref="LastModifiedBy"/> are then null).
/// </summary>
public class SpaceAgentPolicyDto
{
    public int SpaceId { get; set; }

    public AgentAccess AgentAccess { get; set; }

    public MediumRiskMode MediumRiskMode { get; set; }

    public bool IsDefault { get; set; }

    public DateTimeOffset? LastModifiedDate { get; set; }

    public int? LastModifiedBy { get; set; }
}
