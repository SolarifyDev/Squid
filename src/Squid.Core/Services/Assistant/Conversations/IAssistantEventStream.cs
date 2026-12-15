using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Conversations;

/// <summary>What a client reads while a run works: the run's events from the table, so it works whichever replica runs the run and whichever answers the request.</summary>
public interface IAssistantEventStream : IScopedDependency
{
    /// <summary>
    /// The run's events after <paramref name="after"/>, as they are written, ending after the run's last event (<c>run.finished</c>) or when <paramref name="ct"/> is cancelled (the client left).
    /// Throws <c>AssistantConversationNotFoundException</c> or <c>AssistantRunNotFoundException</c> when the run is not in the caller's conversation.
    /// </summary>
    IAsyncEnumerable<AssistantEventDto> StreamAsync(Guid conversationId, Guid runId, long after, CancellationToken ct);
}
