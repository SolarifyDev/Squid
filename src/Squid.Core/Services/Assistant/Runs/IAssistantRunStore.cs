using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Runs;

/// <summary>
/// The worker side of the assistant's tables: claiming a run under a lease and everything a run writes. Every write a run makes is compare-and-set on the run's attempt (and an
/// active status), taken under the run's row lock: a worker that lost its lease, and so holds an older attempt, changes nothing, and learns it from a false answer.
/// </summary>
public interface IAssistantRunStore : ISingletonDependency
{
    /// <summary>
    /// Takes the oldest run that is queued, active with an expired lease, or waiting for an approval that has expired, for <paramref name="owner"/> (<c>FOR UPDATE SKIP LOCKED</c>, so two claimers never get the same run): the
    /// attempt goes up by one and the lease runs for <paramref name="lease"/>. Null when there is none.
    /// </summary>
    Task<ClaimedRun> TryClaimAsync(string owner, TimeSpan lease, CancellationToken ct);

    /// <summary>
    /// The same claim, with <paramref name="includeBuiltin"/> saying whether runs the server answers with its own model may be taken (false while the built-in assistant is switched off: its queued runs then wait, as they always did). Runs of a person's own
    /// computer are never taken to be answered, only to settle the approval they wait for (once decided or expired) and to end one that is being cancelled: the computer's own runner takes every other.
    /// </summary>
    Task<ClaimedRun> TryClaimAsync(string owner, TimeSpan lease, bool includeBuiltin, CancellationToken ct);

    /// <summary>Ends the runs taken over too often (<see cref="AssistantRunStore.MaxTakeovers"/>): Failed with <c>AttemptsExhausted</c>, with their final events. Part of every claim; also run by a runner's.</summary>
    Task EndExhaustedAsync(CancellationToken ct);

    /// <summary>Extends the lease of the attempt; answers the run's status, or null when the attempt no longer holds the run (taken over, or ended).</summary>
    Task<AssistantRunStatus?> RenewLeaseAsync(Guid runId, int attempt, TimeSpan lease, CancellationToken ct);

    /// <summary>Gives the run back at once, for a worker that is shutting down: a Running run is Queued again, so another replica claims it without waiting for the lease to run out and without it counting as a takeover; a Cancelling run keeps that status. Compare-and-set on the attempt; false when the attempt no longer holds the run.</summary>
    Task<bool> ReleaseLeaseAsync(Guid runId, int attempt, CancellationToken ct);

    Task<RunOwner> FindOwnerAsync(Guid conversationId, CancellationToken ct);

    Task<List<ModelMessage>> LoadMessagesAsync(Guid conversationId, CancellationToken ct);

    /// <summary>Saves one finished turn: its messages in order (an assistant message and the tool results that answer its calls), and what it cost. All or nothing. False when the attempt lost the run.</summary>
    Task<bool> AppendTurnAsync(Guid runId, int attempt, IReadOnlyList<ModelMessage> messages, ModelUsage usage, CancellationToken ct);

    /// <summary>
    /// The last turn of a run and its end in one transaction: the turn's messages and cost, <paramref name="events"/> (the turn's own), then the run finished Completed with its final <c>run.finished</c> event. Nothing can stop between the answer being saved
    /// and the run being finished, so a run is never taken over with its answer already given. False when the attempt lost the run.
    /// </summary>
    Task<bool> CompleteWithTurnAsync(Guid runId, int attempt, IReadOnlyList<ModelMessage> messages, ModelUsage usage, IReadOnlyList<RunEvent> events, CancellationToken ct);

    /// <summary>
    /// <see cref="CompleteWithTurnAsync"/> with the extras of a run of a person's own computer (<see cref="RunCompletion.ClearsLocalTurn"/>). The two are one write.
    /// </summary>
    Task<bool> CompleteAsync(Guid runId, int attempt, RunCompletion completion, CancellationToken ct);

    /// <summary>Appends events to the run's stream, in order. False when the attempt lost the run.</summary>
    Task<bool> AppendEventsAsync(Guid runId, int attempt, IReadOnlyList<RunEvent> events, CancellationToken ct);

    /// <summary>
    /// Stops the run to wait for a person's approval, in one transaction: the turn so far, what it cost, the awaiting state (the plan, the call that asked, its exact arguments, the approval's expiry), the status <c>AwaitingApproval</c>
    /// with no lease, and the events. If the approval was already decided, the run is queued again at once. False when the attempt lost the run (or it is being cancelled): nothing is written.
    /// </summary>
    Task<bool> PauseAsync(Guid runId, int attempt, RunPause pause, CancellationToken ct);

    /// <summary>Replaces the tool message that said the call was waiting with its real result, clears the awaiting state and writes the events, in one transaction. False when the attempt lost the run.</summary>
    Task<bool> ResolveAwaitedAsync(Guid runId, int attempt, RunResolution resolution, CancellationToken ct);

    /// <summary>Ends the run with <paramref name="outcome"/> and writes its final events (<c>run.failed</c> for a failure, then <c>run.finished</c> with the token totals) in the same transaction. Whatever way a run ends, but completing, the approvals still pending for it are rejected (nothing waits for a person any more). False when the attempt lost the run.</summary>
    Task<bool> FinishAsync(Guid runId, int attempt, RunOutcome outcome, CancellationToken ct);
}
