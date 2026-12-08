namespace Squid.Core.Services.AiAgents.Exceptions;

/// <summary>The space lets AI agents only read and preview plans (its agent policy is ReadOnly), and this is a change. Mapped to 403; nothing ran and no idempotency key was reserved.</summary>
public sealed class AiAgentWritesDisabledException(int spaceId, string messageType) : InvalidOperationException("AI agents may only read and preview plans in this space; a person must make this change")
{
    public const string ErrorKind = "AiAgentWritesDisabled";

    public int SpaceId { get; } = spaceId;

    public string MessageType { get; } = messageType;
}
