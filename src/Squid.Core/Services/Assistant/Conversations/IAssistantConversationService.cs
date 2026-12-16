using Squid.Message.Commands.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Message.Requests.Assistant;
using Squid.Message.Response;

namespace Squid.Core.Services.Assistant.Conversations;

/// <summary>
/// A person's conversations with the assistant. Starting, sending and cancelling need a person signed in interactively (never an API key or an AI agent), the assistant switched on, and a
/// space where AI agents are not disabled. Everything is scoped to the caller's own conversations: someone else's is not found, never forbidden, and so is one whose space the caller is no longer a member of.
/// </summary>
public interface IAssistantConversationService : IScopedDependency
{
    Task<AssistantConversationDto> CreateAsync(CreateAssistantConversationCommand command, CancellationToken ct);

    Task<PagedResult<AssistantConversationDto>> ListAsync(ListAssistantConversationsRequest request, CancellationToken ct);

    Task<AssistantConversationDetailDto> GetAsync(Guid conversationId, CancellationToken ct);

    Task<AssistantMessageSentDto> SendAsync(SendAssistantMessageCommand command, CancellationToken ct);

    Task<AssistantRunDto> CancelAsync(CancelAssistantRunCommand command, CancellationToken ct);

    Task<AssistantRunDto> GetRunAsync(Guid conversationId, Guid runId, CancellationToken ct);

    /// <summary>Removes the caller's conversation with its messages, runs and events. Needs no space: the owner may remove their own transcript after losing access to its space. 409 while a run is active in it.</summary>
    Task DeleteAsync(DeleteAssistantConversationCommand command, CancellationToken ct);
}
