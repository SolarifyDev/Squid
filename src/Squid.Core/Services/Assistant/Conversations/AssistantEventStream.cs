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

    /// <summary>How often the table is read while the run waits for a person's approval: nothing is written for as long as the person takes, and the first thing written after the decision is not urgent to the millisecond. Back to <see cref="PollInterval"/> once the run works again.</summary>
    public static readonly TimeSpan AwaitingPollInterval = TimeSpan.FromSeconds(2);

    private const int PageSize = 200;

    public async IAsyncEnumerable<AssistantEventDto> StreamAsync(Guid conversationId, Guid runId, long after, [EnumeratorCancellation] CancellationToken ct)
    {
        await EnsureOwnRunAsync(conversationId, runId, ct).ConfigureAwait(false);

        var cursor = after;

        while (!ct.IsCancellationRequested)
        {
            var status = await ReadStatusAsync(conversationId, runId, ct).ConfigureAwait(false);
            var events = await store.ListEventsAsync(runId, cursor, PageSize, ct).ConfigureAwait(false);

            foreach (var ev in events)
            {
                cursor = ev.Seq;

                yield return ev;

                if (ev.Kind == AssistantEventKinds.RunFinished) yield break;
            }

            if (events.Count == 0 && HasEnded(status)) yield break;

            if (events.Count < PageSize) await Task.Delay(PollIntervalFor(status), ct).ConfigureAwait(false);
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

    /// <summary>How long to wait before reading again, by where the run is when it was last read.</summary>
    public static TimeSpan PollIntervalFor(AssistantRunStatus? status) => status == AssistantRunStatus.AwaitingApproval ? AwaitingPollInterval : PollInterval;

    // A run that ended wrote its last event in the same transaction as its status, so an end read BEFORE the events were read and an empty read after it means nothing is still to come. A run that waits for an approval has not ended: the stream stays open for the decision and the resumed turn.
    private async Task<AssistantRunStatus?> ReadStatusAsync(Guid conversationId, Guid runId, CancellationToken ct) => (await store.FindRunAsync(conversationId, runId, ct).ConfigureAwait(false))?.Status;

    private static bool HasEnded(AssistantRunStatus? status) => status is null or AssistantRunStatus.Completed or AssistantRunStatus.Failed or AssistantRunStatus.Cancelled;
}
