namespace Squid.Core.Services.Assistant.Conversations.Exceptions;

/// <summary>The conversation (or the run in it) does not exist, or is not the caller's: the two are never told apart. Mapped to 404.</summary>
public sealed class AssistantConversationNotFoundException(Guid conversationId) : InvalidOperationException($"Assistant conversation {conversationId} was not found")
{
    public const string ErrorKind = "AssistantConversationNotFound";

    public Guid ConversationId { get; } = conversationId;
}
