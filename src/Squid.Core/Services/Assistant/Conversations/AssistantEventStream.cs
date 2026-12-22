using System.Diagnostics;
using System.Runtime.CompilerServices;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Conversations;

/// <inheritdoc cref="IAssistantEventStream"/>
public sealed class AssistantEventStream : IAssistantEventStream
{
    private readonly IAssistantConversationStore _store;
    private readonly ICurrentUser _currentUser;
    private readonly ISpaceMembershipResolver _membership;
    private readonly TimeSpan _recheckInterval;

    public AssistantEventStream(IAssistantConversationStore store, ICurrentUser currentUser, ISpaceMembershipResolver membership) : this(store, currentUser, membership, MembershipRecheckInterval)
    {
    }

    internal AssistantEventStream(IAssistantConversationStore store, ICurrentUser currentUser, ISpaceMembershipResolver membership, TimeSpan recheckInterval)
    {
        _store = store;
        _currentUser = currentUser;
        _membership = membership;
        _recheckInterval = recheckInterval;
    }

    /// <summary>How often an open stream asks again whether its owner is still a member of the conversation's space; a stream whose owner is not ends.</summary>
    public static readonly TimeSpan MembershipRecheckInterval = TimeSpan.FromSeconds(30);

    /// <summary>How often the table is read while no new event is there.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>How often the table is read while the run waits for a person's approval: nothing is written for as long as the person takes, and the first thing written after the decision is not urgent to the millisecond. Back to <see cref="PollInterval"/> once the run works again.</summary>
    public static readonly TimeSpan AwaitingPollInterval = TimeSpan.FromSeconds(2);

    private const int PageSize = 200;

    public async IAsyncEnumerable<AssistantEventDto> StreamAsync(Guid conversationId, Guid runId, long after, [EnumeratorCancellation] CancellationToken ct)
    {
        await EnsureOwnRunAsync(conversationId, runId, ct).ConfigureAwait(false);

        var cursor = after;
        var checkedAt = Stopwatch.StartNew();

        while (!ct.IsCancellationRequested)
        {
            if (checkedAt.Elapsed >= _recheckInterval)
            {
                if (!await IsStillMemberAsync(conversationId, ct).ConfigureAwait(false)) yield break;

                checkedAt.Restart();
            }

            var status = await ReadStatusAsync(conversationId, runId, ct).ConfigureAwait(false);
            var events = await _store.ListEventsAsync(runId, cursor, PageSize, ct).ConfigureAwait(false);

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
        var userId = _currentUser.Id ?? throw new AssistantConversationNotFoundException(conversationId);

        var conversation = await _store.FindAsync(conversationId, userId, ct).ConfigureAwait(false) ?? throw new AssistantConversationNotFoundException(conversationId);

        if (!await _membership.IsMemberAsync(userId, conversation.SpaceId, ct).ConfigureAwait(false))
            throw new AssistantConversationNotFoundException(conversationId);

        if (await _store.FindRunAsync(conversationId, runId, ct).ConfigureAwait(false) == null)
            throw new AssistantRunNotFoundException(runId);
    }

    private async Task<bool> IsStillMemberAsync(Guid conversationId, CancellationToken ct)
    {
        var userId = _currentUser.Id ?? throw new AssistantConversationNotFoundException(conversationId);
        var conversation = await _store.FindAsync(conversationId, userId, ct).ConfigureAwait(false);

        return conversation != null && await _membership.IsMemberAsync(userId, conversation.SpaceId, ct).ConfigureAwait(false);
    }

    /// <summary>How long to wait before reading again, by where the run is when it was last read.</summary>
    public static TimeSpan PollIntervalFor(AssistantRunStatus? status) => status == AssistantRunStatus.AwaitingApproval ? AwaitingPollInterval : PollInterval;

    // A run that ended wrote its last event in the same transaction as its status, so an end read BEFORE the events were read and an empty read after it means nothing is still to come. A run that waits for an approval has not ended: the stream stays open for the decision and the resumed turn.
    private async Task<AssistantRunStatus?> ReadStatusAsync(Guid conversationId, Guid runId, CancellationToken ct) => (await _store.FindRunAsync(conversationId, runId, ct).ConfigureAwait(false))?.Status;

    private static bool HasEnded(AssistantRunStatus? status) => status is null or AssistantRunStatus.Completed or AssistantRunStatus.Failed or AssistantRunStatus.Cancelled;
}
