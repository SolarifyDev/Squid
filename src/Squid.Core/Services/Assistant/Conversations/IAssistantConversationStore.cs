using Squid.Message.Models.Assistant;
using Squid.Message.Response;

namespace Squid.Core.Services.Assistant.Conversations;

/// <summary>The engine a new conversation is stored with: the built-in one, or a harness on one of the person's computers.</summary>
public sealed record AssistantEngineSelection(string Kind, Guid? RunnerId, string Harness)
{
    public static AssistantEngineSelection Builtin { get; } = new(AssistantEngineKinds.Builtin, null, null);
}

/// <summary>The only reader and writer of the conversation side of the assistant's tables for a person's requests. Everything is scoped by the owning user: another person's conversation reads as absent (null), never as forbidden.</summary>
public interface IAssistantConversationStore : ISingletonDependency
{
    /// <summary>A conversation answered by the built-in engine.</summary>
    Task<AssistantConversationDto> CreateAsync(int userId, int spaceId, string title, CancellationToken ct);

    /// <summary>A conversation with the engine it keeps for good.</summary>
    Task<AssistantConversationDto> CreateAsync(int userId, int spaceId, string title, AssistantEngineSelection engine, CancellationToken ct);

    Task<PagedResult<AssistantConversationDto>> ListAsync(int userId, int spaceId, int skip, int take, CancellationToken ct);

    /// <summary>The user's own conversation; null when there is none with the id or it is someone else's.</summary>
    Task<AssistantConversationDto> FindAsync(Guid conversationId, int userId, CancellationToken ct);

    Task<List<AssistantMessageDto>> ListMessagesAsync(Guid conversationId, CancellationToken ct);

    Task<AssistantRunDto> FindActiveRunAsync(Guid conversationId, CancellationToken ct);

    /// <summary>The conversation's most recent run whatever its status, or null when it never ran.</summary>
    Task<AssistantRunDto> FindLastRunAsync(Guid conversationId, CancellationToken ct);

    Task<AssistantRunDto> FindRunAsync(Guid conversationId, Guid runId, CancellationToken ct);

    /// <summary>
    /// Adds the user's message and queues the run that answers it, in one transaction under the conversation's row lock. Throws <c>AssistantRunActiveException</c> when a run is active
    /// (the database's unique index says so, so two sends racing cannot both win), and <c>AssistantConversationNotFoundException</c> for a conversation that is not the user's.
    /// </summary>
    Task<AssistantMessageSentDto> SendAsync(Guid conversationId, int userId, string text, CancellationToken ct);

    /// <summary>
    /// Asks an active run to stop: a queued run, or one waiting for a person's approval, ends as Cancelled at once (with its final event; the waiting run's pending approval is rejected in the same transaction), a running one becomes Cancelling and its worker ends it. A run that already ended is
    /// returned as it is. Null when the run is not in the user's conversation.
    /// </summary>
    Task<AssistantRunDto> CancelAsync(Guid conversationId, Guid runId, int userId, CancellationToken ct);

    /// <summary>
    /// Removes the user's conversation with its messages, runs and events, and the approvals its runs left, in one transaction under the conversation's row lock (a send waits for it, then finds nothing).
    /// Throws <c>AssistantConversationNotFoundException</c> for a conversation that is not the user's and <c>AssistantRunActiveException</c> while a run is active in it.
    /// </summary>
    Task DeleteAsync(Guid conversationId, int userId, CancellationToken ct);

    /// <summary>
    /// Removes every conversation of a space, whoever owns it and whatever its runs do, with what <see cref="DeleteAsync"/> removes, inside <paramref name="transaction"/> (the one that deletes the space): nothing is committed here,
    /// so a failure on either side leaves both the space and its conversations.
    /// </summary>
    Task DeleteBySpaceAsync(int spaceId, System.Data.Common.DbTransaction transaction, CancellationToken ct);

    /// <summary>The run's events after <paramref name="after"/>, in order.</summary>
    Task<List<AssistantEventDto>> ListEventsAsync(Guid runId, long after, int take, CancellationToken ct);
}
