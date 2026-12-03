namespace Squid.Message.Models.AiAgents;

/// <summary>
/// What a caller sent along with a call besides the message itself: the <c>Idempotency-Key</c> header. <see cref="AppliedPlanId"/> is set only
/// by the server's own plan driver on an operation it runs while applying that plan, never from anything a client sends: it tells the risk
/// gate the operation's risk was confirmed by the plan.
/// </summary>
public sealed record AgentCallCredentials(string IdempotencyKey, string AppliedPlanId = null);
