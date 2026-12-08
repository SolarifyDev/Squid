using Squid.Core.Services.Idempotency;

namespace Squid.Core.Services.AiAgents.Exceptions;

/// <summary>An AI agent sent a change directly without an <c>Idempotency-Key</c>, so a retry could run it twice. Mapped to 428; nothing ran.</summary>
public sealed class IdempotencyKeyRequiredException(string messageType) : InvalidOperationException($"AI agents must send an {IdempotencyHeaders.Key} header with every change they send directly, so a retry runs it once")
{
    public const string ErrorKind = "IdempotencyKeyRequired";

    public string MessageType { get; } = messageType;
}
