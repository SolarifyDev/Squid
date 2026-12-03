using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;

namespace Squid.Message.Models.AiAgents;

/// <summary>
/// Everything the risk gate decides an AI agent's submitted message on: how it came in, the space's policy, its effective risk (the declared
/// tier, raised to High when it touches a protected environment), whether it can be planned at all and whether it carries an Idempotency-Key.
/// </summary>
public sealed record AgentCallFacts(AgentCallKind Kind, AgentAccess Access, MediumRiskMode MediumRiskMode, ChangeRisk Risk, bool Plannable, bool HasIdempotencyKey);
