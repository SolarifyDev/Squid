namespace Squid.Message.Enums.AiAgents;

/// <summary>What AI agents may do in a space. Stored as <c>smallint</c> in <c>space_agent_policy.agent_access</c>; the values are persisted, never renumber.</summary>
public enum AgentAccess : short
{
    /// <summary>AI agents may read, and change what their risk allows: a Low change with an Idempotency-Key, anything heavier through a plan.</summary>
    Enabled = 1,

    /// <summary>AI agents may only read and preview plans; every change they send is refused.</summary>
    ReadOnly = 2,

    /// <summary>AI agents are refused everything in the space, reads included.</summary>
    Disabled = 3
}
