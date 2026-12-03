namespace Squid.Message.Enums.AiAgents;

/// <summary>How an AI agent may send a Medium-risk change in a space. Stored as <c>smallint</c> in <c>space_agent_policy.medium_risk_mode</c>; the values are persisted, never renumber.</summary>
public enum MediumRiskMode : short
{
    /// <summary>Only through a previewed plan (POST api/v2/plans, then plans/apply).</summary>
    Plan = 1,

    /// <summary>Sent directly like a Low change, with an Idempotency-Key.</summary>
    Direct = 2
}
