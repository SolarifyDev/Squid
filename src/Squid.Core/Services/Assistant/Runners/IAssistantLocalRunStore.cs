using Squid.Core.Services.Assistant.Runs;

namespace Squid.Core.Services.Assistant.Runners;

/// <summary>What <see cref="IAssistantLocalRunStore.AppendTextAsync"/> found: the run's status for the runner (null when the attempt no longer holds the run), whether the call repeated a sequence number it had already stored, and whether the attempt has an apply that waits for a person.</summary>
public sealed record TextAppended(string Status, bool Duplicate, bool AwaitingApproval = false);

/// <summary>What <see cref="IAssistantLocalRunStore.HeartbeatAsync"/> found: the run's status (Running or Cancelling) and whether the attempt has an apply that waits for a person.</summary>
public sealed record RunPulse(string Status, bool AwaitingApproval);

/// <summary>What <see cref="IAssistantLocalRunStore.BeginToolCallAsync"/> found: whether the attempt still holds the run, and whether an apply of this attempt already waits for a person.</summary>
public sealed record ToolCallBegun(bool Held, bool AlreadyAwaiting);

/// <summary>
/// The worker side of the "My computer" engine: what a runner takes (only runs of conversations bound to it), and what it and its harness write during an attempt. As for <see cref="IAssistantRunStore"/> every write names the attempt and is taken
/// under the run's row lock: an attempt that lost the run changes nothing and learns it from the answer. Every statement that names a runner also names the conversation's runner, so a runner can never touch another's run.
/// </summary>
public interface IAssistantLocalRunStore : ISingletonDependency
{
    /// <summary>
    /// Takes the oldest run of a conversation bound to <paramref name="runnerId"/> that is queued (and not waiting for the server to settle an approval), or that this runner's earlier attempt left with its lease run out: the attempt goes up by
    /// one, the lease runs for <see cref="AssistantRunnerLimits.Lease"/> and <paramref name="runTokenHash"/> becomes the only token that works for it. Runs taken over too often are ended first. Null when there is none.
    /// </summary>
    Task<LocalClaim> ClaimAsync(Guid runnerId, string runTokenHash, CancellationToken ct);

    /// <summary>The attempt a run token is for, while it holds the run (Running or Cancelling, lease not run out); null otherwise.</summary>
    Task<AssistantRunIdentity> FindByRunTokenHashAsync(string runTokenHash, CancellationToken ct);

    /// <summary>The run if it belongs to a conversation bound to <paramref name="runnerId"/>, whatever its status; null otherwise.</summary>
    Task<LocalRunState> FindRunAsync(Guid runId, Guid runnerId, CancellationToken ct);

    /// <summary>Extends the lease of the attempt; the run's status (Running or Cancelling) and whether an apply of the attempt waits for a person, or null when the attempt no longer holds the run.</summary>
    Task<RunPulse> HeartbeatAsync(Guid runId, Guid runnerId, int attempt, CancellationToken ct);

    /// <summary>Stores a piece of the harness's text and, once, its <c>text.delta</c> event; also extends the lease. Throws <c>RunnerTextTooLongException</c> when the run's text would pass its limit (nothing is written then).</summary>
    Task<TextAppended> AppendTextAsync(Guid runId, Guid runnerId, int attempt, int seq, string text, CancellationToken ct);

    /// <summary>Records that the harness called a tool through /mcp, with <paramref name="started"/> (the <c>tool.started</c> event), and extends the lease.</summary>
    Task<ToolCallBegun> BeginToolCallAsync(Guid runId, int attempt, string toolCallId, string name, string argumentsJson, RunEvent started, CancellationToken ct);

    /// <summary>Records the tool call's answer and, unless it waits for a person (<paramref name="awaitingPlanId"/>), its <c>tool.finished</c> event. False when the attempt no longer holds the run.</summary>
    Task<bool> FinishToolCallAsync(Guid runId, int attempt, string toolCallId, string resultText, bool isError, string awaitingPlanId, RunEvent finished, CancellationToken ct);

    Task<LocalTurn> LoadTurnAsync(Guid runId, int attempt, CancellationToken ct);

    /// <summary>Notes which harness version and model answered (for the audit trail), whatever the run's status.</summary>
    Task RecordAnsweredByAsync(Guid runId, string harnessVersion, string model, CancellationToken ct);

    /// <summary>
    /// Ends, as Failed with <c>RunnerOffline</c>, the runs whose computer went away: one that waited in the queue for it longer than <see cref="AssistantRunnerLimits.OfflineRunTimeout"/> while it was not online, and one that was answering and whose lease ran out while the
    /// computer has not been seen for that long. In one transaction the approvals they waited for are rejected and what they had reported is stored as messages. How many.
    /// </summary>
    Task<int> FailOfflineAsync(CancellationToken ct);

    /// <summary>With "My computer" switched off: ends every local run that has not ended, Failed with <c>AssistantDisabled</c>, as <see cref="FailOfflineAsync"/> does. How many.</summary>
    Task<int> FailSwitchedOffAsync(CancellationToken ct);

    /// <summary>Whether the server's worker has anything of "My computer" to look after: a computer that was not revoked, or a local run that has not ended (whatever the switch says).</summary>
    Task<bool> AnyWorkAsync(CancellationToken ct);
}
