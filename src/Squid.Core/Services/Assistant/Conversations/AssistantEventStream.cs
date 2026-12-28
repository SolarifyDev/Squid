using System.Runtime.CompilerServices;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.LiveEvents;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Conversations;

/// <inheritdoc cref="IAssistantEventStream"/>
public sealed class AssistantEventStream(IAssistantConversationStore store, ILiveWatcher watcher, LiveEventSetting setting) : IAssistantEventStream
{
    private const int PageSize = 200;

    public async IAsyncEnumerable<AssistantEventDto> StreamAsync(Guid conversationId, Guid runId, long after, [EnumeratorCancellation] CancellationToken ct)
    {
        using var changes = watcher.Watch(LiveTopic.AssistantRun(runId));

        var cursor = after;

        while (true)
        {
            var hasEnded = await HasEndedAsync(conversationId, runId, ct).ConfigureAwait(false);
            var events = await store.ListEventsAsync(runId, cursor, PageSize, ct).ConfigureAwait(false);

            foreach (var ev in events)
            {
                cursor = ev.Seq;

                yield return ev;

                if (ev.Kind == AssistantEventKinds.RunFinished) yield break;
            }

            if (events.Count == 0 && hasEnded) yield break;

            if (events.Count < PageSize) await changes.WaitAsync(setting.FallbackRead, ct).ConfigureAwait(false);
        }
    }

    // A run that ended wrote its last event in the same transaction as its status, so an end read BEFORE the events were read and an empty read after it means nothing is still to come. A run that waits for an approval has not ended: the stream stays open for the decision and the resumed turn.
    private async Task<bool> HasEndedAsync(Guid conversationId, Guid runId, CancellationToken ct) => (await store.FindRunAsync(conversationId, runId, ct).ConfigureAwait(false))?.Status is null or AssistantRunStatus.Completed or AssistantRunStatus.Failed or AssistantRunStatus.Cancelled;
}
