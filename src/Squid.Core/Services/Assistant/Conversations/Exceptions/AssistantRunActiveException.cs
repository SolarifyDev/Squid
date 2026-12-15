namespace Squid.Core.Services.Assistant.Conversations.Exceptions;

/// <summary>A run is already working in the conversation: wait for it or cancel it. Mapped to 409.</summary>
public sealed class AssistantRunActiveException(Guid conversationId) : InvalidOperationException("The assistant is still answering the previous message in this conversation. Wait for it to finish or cancel it")
{
    public const string ErrorKind = "AssistantRunActive";

    public Guid ConversationId { get; } = conversationId;
}
