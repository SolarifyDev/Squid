namespace Squid.Core.Services.Assistant.Conversations.Exceptions;

/// <summary>The caller is not a member of the space a conversation was to work in. Mapped to 403.</summary>
public sealed class AssistantSpaceNotAccessibleException(int spaceId) : InvalidOperationException($"You are not a member of space {spaceId}")
{
    public const string ErrorKind = "AssistantSpaceNotAccessible";

    public int SpaceId { get; } = spaceId;
}
