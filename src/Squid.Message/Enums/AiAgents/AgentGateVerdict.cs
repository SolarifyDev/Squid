namespace Squid.Message.Enums.AiAgents;

/// <summary>What the risk gate decides for a message an AI agent submitted.</summary>
public enum AgentGateVerdict
{
    Allowed,

    /// <summary>The space refuses AI agents entirely (403 AiAgentAccessDisabled).</summary>
    AccessDisabled,

    /// <summary>The space lets AI agents only read and preview (403 AiAgentWritesDisabled).</summary>
    WritesDisabled,

    /// <summary>A direct change needs an Idempotency-Key (428 IdempotencyKeyRequired).</summary>
    IdempotencyKeyRequired,

    /// <summary>The change is too risky to send directly; preview and apply it as a plan (428 PlanRequired).</summary>
    PlanRequired,

    /// <summary>The change would need a plan but cannot be planned (its body is a stream), so AI agents cannot make it (403 NotAvailableToAiAgents).</summary>
    NotAvailable
}
