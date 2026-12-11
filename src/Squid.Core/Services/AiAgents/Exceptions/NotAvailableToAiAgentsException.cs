namespace Squid.Core.Services.AiAgents.Exceptions;

/// <summary>
/// An AI agent sent directly a change it may only make through a plan, and the change cannot be planned (its body is a stream a plan cannot hash
/// and send again). Mapped to 403: a person must make it. Nothing ran and no idempotency key was reserved.
/// </summary>
public sealed class NotAvailableToAiAgentsException(string messageType) : InvalidOperationException("AI agents may only make this change through a plan, and it cannot be planned; a person must make it")
{
    public const string ErrorKind = "NotAvailableToAiAgents";

    public string MessageType { get; } = messageType;
}
