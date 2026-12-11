using Squid.Message.Enums.AiAgents;

namespace Squid.Core.Settings.AiAgents;

/// <summary>What AI agents may do in a space that sets nothing of its own. Code defaults only.</summary>
public class AgentPolicySetting : IConfigurationSetting
{
    public AgentAccess DefaultAgentAccess { get; set; } = AgentAccess.Enabled;

    public MediumRiskMode DefaultMediumRiskMode { get; set; } = MediumRiskMode.Plan;
}
