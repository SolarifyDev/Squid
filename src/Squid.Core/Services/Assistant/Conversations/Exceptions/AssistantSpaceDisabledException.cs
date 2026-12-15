namespace Squid.Core.Services.Assistant.Conversations.Exceptions;

/// <summary>The space's agent policy disables AI agents, and the assistant is one: it is not available there. Mapped to 403.</summary>
public sealed class AssistantSpaceDisabledException(int spaceId) : InvalidOperationException($"The assistant is not available in space {spaceId}: AI agents are disabled there")
{
    public const string ErrorKind = "AssistantSpaceDisabled";

    public int SpaceId { get; } = spaceId;
}
