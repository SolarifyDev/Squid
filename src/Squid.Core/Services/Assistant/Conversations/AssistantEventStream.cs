using System.Runtime.CompilerServices;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Conversations;

/// <inheritdoc cref="IAssistantEventStream"/>
public sealed class AssistantEventStream(IAssistantConversationStore store, ICurrentUser currentUser) : IAssistantEventStream
{
    /// <summary>How often the table is read while no new event is there.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private const int PageSize = 200;

    public async IAsyncEnumerable<AssistantEventDto> StreamAsync(Guid conversationId, Guid runId, long after, [EnumeratorCancellation] CancellationToken ct)
    {
        await EnsureOwnRunAsync(conversationId, runId, ct).ConfigureAwait(false);

        var cursor = after;

        while (!ct.IsCancellationRequested)
        {
            var ended = await HasEndedAsync(conversationId, runId, ct).ConfigureAwait(false);
            var events = await store.ListEventsAsync(runId, cursor, PageSize, ct).ConfigureAwait(false);

            foreach (var ev in events)
            {
                cursor = ev.Seq;

                yield return ev;

                if (ev.Kind == AssistantEventKinds.RunFinished) yield break;
            }

            if (events.Count == 0 && ended) yield break;

            if (events.Count < PageSize) await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }

    private async Task EnsureOwnRunAsync(Guid conversationId, Guid runId, CancellationToken ct)
    {
        var userId = currentUser.Id ?? throw new AssistantConversationNotFoundException(conversationId);

        if (await store.FindAsync(conversationId, userId, ct).ConfigureAwait(false) == null)
            throw new AssistantConversationNotFoundException(conversationId);

        if (await store.FindRunAsync(conversationId, runId, ct).ConfigureAwait(false) == null)
            throw new AssistantRunNotFoundException(runId);
    }

    // A run that ended wrote its last event in the same transaction as its status, so an end read BEFORE the events were read and an empty read after it means nothing is still to come.
    private async Task<bool> HasEndedAsync(Guid conversationId, Guid runId, CancellationToken ct)
    {
        var run = await store.FindRunAsync(conversationId, runId, ct).ConfigureAwait(false);

        return run == null || run.Status is AssistantRunStatus.Completed or AssistantRunStatus.Failed or AssistantRunStatus.Cancelled;
    }
}
