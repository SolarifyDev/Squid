namespace Squid.Core.Services.AiAgents.Exceptions;

/// <summary>An AI agent sent a command a person must send (<c>[HumanOnly]</c>). Mapped to 403; nothing ran and no idempotency key was reserved.</summary>
public sealed class HumanOnlyOperationException(string messageType) : InvalidOperationException("This operation must be performed by a person; AI agents cannot perform it")
{
    public const string ErrorKind = "HumanOnlyOperation";

    public string MessageType { get; } = messageType;
}
