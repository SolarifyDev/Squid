namespace Squid.Core.Services.DeploymentExecution;

/// <summary>
/// Stops the agent scripts a task still has in flight. A pause deliberately leaves the agent script running (its ticket stays on the checkpoint so
/// a resume re-attaches), so a task that is then CANCELLED without ever resuming would orphan that script unless something cancels it. Called
/// by every path that finishes a task without a running pipeline — cancelling a Paused task, the lease reaper completing a Cancelling task whose
/// owner died, the operator's force-cancel — immediately before the checkpoint (the only record of the tickets) is deleted.
///
/// <para>Calls are bounded. A skipped or unconfirmed stop keeps the task active on the ordinary cancellation path.</para>
/// </summary>
public interface IInFlightScriptCanceller : IScopedDependency
{
    Task CancelAllAsync(int serverTaskId, CancellationToken ct = default);

    /// <summary>True only if no recorded script is still running or unconfirmed.</summary>
    Task<bool> TryCancelAllAsync(int serverTaskId, CancellationToken ct = default);

    /// <summary>Persists an empty ticket ledger before the Runbook transitions to a terminal state.</summary>
    Task<bool> TryCancelAllAndClearAsync(int serverTaskId, CancellationToken ct = default);
}
