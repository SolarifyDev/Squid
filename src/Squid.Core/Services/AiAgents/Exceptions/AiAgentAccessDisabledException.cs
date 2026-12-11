namespace Squid.Core.Services.AiAgents.Exceptions;

/// <summary>The space refuses AI agents entirely (its agent policy is Disabled), reads included. Mapped to 403; nothing ran and no idempotency key was reserved.</summary>
public sealed class AiAgentAccessDisabledException(int spaceId) : InvalidOperationException("AI agents are disabled in this space; a system administrator can enable them in the space's AI agent policy")
{
    public const string ErrorKind = "AiAgentAccessDisabled";

    public int SpaceId { get; } = spaceId;
}
