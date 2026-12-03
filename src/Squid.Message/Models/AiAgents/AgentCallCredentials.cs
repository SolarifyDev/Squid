namespace Squid.Message.Models.AiAgents;

/// <summary>What a caller sent along with a call besides the message itself: the <c>Idempotency-Key</c> header.</summary>
public sealed record AgentCallCredentials(string IdempotencyKey);
