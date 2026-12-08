namespace Squid.Core.Services.AiAgents.Exceptions;

/// <summary>
/// An AI agent sent a message that acts in a space without landing in one: it names no space (or 0) and none of the resources it names
/// resolves to one. For an agent no space is never the default space nor every space, so no policy could apply and it is refused. Mapped to
/// 403. Nothing ran and no idempotency key was reserved.
/// </summary>
public sealed class AiAgentSpaceUnresolvedException(string messageType) : InvalidOperationException("This call acts in a space but names none; AI agents must send the space with X-Space-Id (or in the request), never 0 or none, and name resources that exist")
{
    public const string ErrorKind = "AiAgentSpaceUnresolved";

    public string MessageType { get; } = messageType;
}
