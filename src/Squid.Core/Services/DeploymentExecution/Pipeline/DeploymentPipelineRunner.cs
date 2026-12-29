using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Cancel;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Enums.Deployments;

namespace Squid.Core.Services.DeploymentExecution.Pipeline;

public sealed class DeploymentPipelineRunner(IEnumerable<IDeploymentPipelinePhase> phases, IDeploymentLifecycle lifecycle, IDeploymentCompletionHandler completion, ITaskCancellationRegistry registry, IServerTaskDataProvider serverTaskDataProvider, ISquidBackgroundJobClient backgroundJobClient, IServerTaskCancelWatcher cancelWatcher = null) : IDeploymentTaskExecutor
{
    private const int CompletionTimeoutSeconds = 30;

    /// <summary>
    /// How long to defer a re-enqueued deployment that could not get its environment
    /// concurrency slot. Cross-process serialization is now DB-enforced (the
    /// <c>ux_server_task_active_per_tag</c> unique index), so a blocked deployment is not
    /// run-anyway and is not held in-process — it stays Pending and is re-dispatched after this
    /// delay (by any pod) until the slot frees. Sibling of the per-machine poll cadence; kept a
    /// plain const matching the prior concurrency-poll settings (no env var).
    /// </summary>
    internal static readonly TimeSpan ConcurrencyRequeueDelay = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Operator escape hatch (Rule 8): maximum wall-clock minutes a single
    /// deployment may run before the pipeline is force-cancelled and the task
    /// fails with <see cref="DeploymentTimeoutException"/>. Unset / blank /
    /// non-positive-integer → <see cref="DefaultDeploymentTimeoutMinutes"/>.
    /// Raise it for long-running deployments (large DB migrations, multi-stage
    /// rollouts) that legitimately exceed the default; leaving it unset
    /// preserves the historical 60-minute behaviour exactly.
    /// </summary>
    public const string DeploymentTimeoutMinutesEnvVar = "SQUID_DEPLOYMENT_TIMEOUT_MINUTES";

    internal const int DefaultDeploymentTimeoutMinutes = 60;
    private static readonly TimeSpan DefaultDeploymentTimeout = TimeSpan.FromMinutes(DefaultDeploymentTimeoutMinutes);

    /// <summary>
    /// Operator escape hatch (Rule 8): controls what happens when a deployment
    /// exceeds <see cref="DeploymentTimeoutMinutesEnvVar"/>. The safe default
    /// (unset / blank / unrecognised) is <c>true</c> — the task is paused and
    /// its checkpoint preserved so it can be resumed (POST tasks/{id}/resume)
    /// instead of failing irrecoverably. Set this env var to a falsey value
    /// (<c>false</c>/<c>0</c>/<c>no</c>/<c>off</c>, case-insensitive) to restore
    /// the historical fail-fast behaviour: a timed-out deployment transitions to
    /// Failed and its checkpoint is deleted. Operators who key alerting off the
    /// terminal Failed state (rather than the resumable Paused state) can opt out
    /// here without a code change.
    /// </summary>
    public const string DeploymentTimeoutResumableEnvVar = "SQUID_DEPLOYMENT_TIMEOUT_RESUMABLE";

    internal const bool DefaultDeploymentTimeoutResumable = true;

    internal const string HostShutdownPauseReason = "the server is shutting down; the deployment is paused and will resume when the job is re-delivered (or can be resumed manually)";

    internal TimeSpan DeploymentTimeout { get; init; } = ResolveDeploymentTimeout();

    /// <summary>The most the lines before an outcome's state write may take; the write keeps its own full budget.</summary>
    internal TimeSpan CompletingBudget { get; init; } = DefaultCompletingBudget;

    internal static readonly TimeSpan DefaultCompletingBudget = TimeSpan.FromSeconds(10);
    internal bool TimeoutResumable { get; init; } = ResolveTimeoutResumable();

    public async Task ProcessAsync(int serverTaskId, CancellationToken ct)
    {
        var ctx = new DeploymentTaskContext { ServerTaskId = serverTaskId };

        var registryCts = registry.Register(serverTaskId);
        using var timeoutCts = new CancellationTokenSource(DeploymentTimeout);
        using var leaseLostCts = new CancellationTokenSource();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(registryCts.Token, ct, timeoutCts.Token, leaseLostCts.Token);

        ctx.ShouldCancelRemoteScript = BuildRemoteScriptCancelDecision(ctx, registryCts, timeoutCts, leaseLostCts, ct);

        IAsyncDisposable cancelWatch = null;
        IDisposable leaseLostLink = null;
        var promoted = false;

        try
        {
            var slot = await EvaluateSlotAsync(serverTaskId, linkedCts.Token).ConfigureAwait(false);

            if (slot == SlotDecision.AlreadyResolved)
            {
                Log.Information("[Deploy] Task {TaskId} is already resolved (terminal or imported from Octopus); skipping run", serverTaskId);
                return;
            }

            if (slot == SlotDecision.SlotBusy)
            {
                await RequeueForConcurrencySlotAsync(serverTaskId, linkedCts.Token).ConfigureAwait(false);
                return;
            }

            lifecycle.Initialize(ctx);

            var ordered = phases.OrderBy(p => p.Order).ToList();

            foreach (var phase in ordered)
            {
                await phase.ExecuteAsync(ctx, linkedCts.Token);

                promoted = promoted || PromoteOnceClaimed(ctx, registryCts);

                cancelWatch ??= StartCancelWatchOnceClaimed(ctx, registryCts);

                leaseLostLink ??= StopWhenLeaseLost(ctx, leaseLostCts);
            }

            if (IsLeaseLost(ctx)) return;

            await lifecycle.EmitAsync(new PackagesReleasedEvent(new DeploymentEventContext()), linkedCts.Token);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(CompletionTimeoutSeconds));

            // P0-A.1 (2026-04-24 audit): cancel wins over fail in the pre-terminal-write
            // race. If the user clicked cancel (registryCts) or the caller cancelled the
            // external token (ct) while a step failure was being captured on the context,
            // the task must end Cancelled — not Failed. Pre-fix the FailureEncountered
            // check ran first and races produced DeploymentFailedEvent while the UI
            // showed "cancel requested". Checkpoint + downstream consumers then latched
            // on the wrong terminal state. We still let timeouts fall through to the
            // OCE handler below (timeoutCts raises OCE mid-execution, not here). Only the user's
            // registry cancel wins here: the external token is the job host shutting down, and once every
            // phase has completed there is nothing left to resume, so the real outcome (Failed/Success) is
            // recorded with the completion writes' own timeout token and the job returns normally.
            //
            // Each branch writes first and announces what was written (see CompleteAsync): a write that yields to a cancel that landed in the row is
            // announced as that cancel, never as the outcome the branch set out to write.
            if (registryCts.Token.IsCancellationRequested)
            {
                await CompleteAsync(() => completion.OnCancelledAsync(ctx, timeout.Token), DeploymentOutcome.Cancelled, new DeploymentCancelledEvent(new DeploymentEventContext()), timeout.Token);
            }
            else if (ctx.FailureEncountered)
            {
                var ex = new InvalidOperationException("One or more steps failed during deployment");
                await CompleteAsync(() => completion.OnFailureAsync(ctx, ex, timeout.Token), DeploymentOutcome.Failed, new DeploymentFailedEvent(new DeploymentEventContext { Exception = ex }), timeout.Token);
            }
            else
            {
                await CompleteAsync(() => completion.OnSuccessAsync(ctx, timeout.Token), DeploymentOutcome.Succeeded, new DeploymentSucceededEvent(new DeploymentEventContext()), timeout.Token);
            }
        }
        catch (DeploymentSuspendedException suspended)
        {
            // Routed through SafeCompleteAsync like every other terminal-handling catch path: OnPausedAsync
            // now writes state, so it can fail (a racing cancel, a DB blip), and an escaping
            // exception here would surface as a hard job failure that contradicts the pause the
            // pipeline already decided on. It was safe to call directly only while it just logged.
            await SafeCompleteAsync(
                ctx,
                () => completion.OnPausedAsync(ctx, CancellationToken.None),
                DeploymentOutcome.Paused,
                new DeploymentPausedEvent(new DeploymentEventContext { PauseReason = suspended.OperatorReason }));
        }
        catch (PublishOvertakenException ex)
        {
            await SafeCompleteAsync(ctx, () => completion.OnOvertakenAsync(ctx, ex, CancellationToken.None), DeploymentOutcome.Cancelled, new DeploymentCancelledEvent(new DeploymentEventContext { Message = ex.Message }));
        }
        catch (OperationCanceledException) when (HasLostLease(ctx))
        {
            // The lease was taken from this run (the reaper recovered the task, another run took it over, or this run could not renew for so long that it
            // must assume so): the lease-lost signal stopped the pipeline. The task belongs to someone else now, so nothing is written — not the state, the
            // checkpoint or a completion record — and the agent scripts are left running for whoever resumes it (see BuildRemoteScriptCancelDecision).
            Log.Warning("[Deploy] Task {TaskId} was stopped because this run lost its lease; leaving the task and its agent scripts to the new owner", serverTaskId);
        }
        catch (OperationCanceledException) when (IsHostShutdown(registryCts, ct))
        {
            // The job host is stopping (Hangfire substitutes its shutdown-linked token for `ct`) and the
            // user did NOT cancel. The task is still Executing, so the Cancelling → Cancelled write of the
            // cancel path could never apply: it would throw, SafeCompleteAsync would swallow it, the job
            // would return normally (Hangfire marks it Succeeded, never re-delivers) and the task would
            // wedge in Executing holding its environment's concurrency slot. Pause instead — checkpoint and
            // in-flight script pointers preserved (the observer left the script running, see
            // BuildRemoteScriptCancelDecision) — then rethrow: Hangfire treats an OperationCanceledException
            // raised while its shutdown token is cancelled as an interrupted job and re-queues it rather
            // than failing it, so the restarted server resumes from the checkpoint.
            if (await IsUserCancelPersistedAsync(serverTaskId).ConfigureAwait(false))
            {
                Log.Information("[Deploy] Task {TaskId} was aborted by its job token but the user had cancelled it; completing the cancel", serverTaskId);

                await SafeCompleteAsync(ctx, () => completion.OnCancelledAsync(ctx, CancellationToken.None), DeploymentOutcome.Cancelled, new DeploymentCancelledEvent(new DeploymentEventContext()));

                return;
            }

            Log.Information("[Deploy] Task {TaskId} interrupted by host shutdown; pausing for resume on job re-delivery", serverTaskId);

            await SafeCompleteAsync(
                ctx,
                () => completion.OnPausedAsync(ctx, CancellationToken.None),
                DeploymentOutcome.Paused,
                new DeploymentPausedEvent(new DeploymentEventContext { PauseReason = HostShutdownPauseReason }));

            throw;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !registryCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            var ex = new DeploymentTimeoutException(serverTaskId, DeploymentTimeout);

            Func<Task<DeploymentOutcome>> onTimeout = TimeoutResumable
                ? () => completion.OnTimedOutAsync(ctx, ex, CancellationToken.None)
                : () => completion.OnFailureAsync(ctx, ex, CancellationToken.None);

            var expected = TimeoutResumable ? DeploymentOutcome.Paused : DeploymentOutcome.Failed;

            await SafeCompleteAsync(ctx, onTimeout, expected, new DeploymentTimedOutEvent(new DeploymentEventContext { Exception = ex }));
        }
        catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
        {
            await SafeCompleteAsync(ctx, () => completion.OnCancelledAsync(ctx, CancellationToken.None), DeploymentOutcome.Cancelled, new DeploymentCancelledEvent(new DeploymentEventContext()));
        }
        catch (ServerTaskOwnedByLiveProcessException ex)
        {
            // A duplicate delivery of a task a live process is still running (or is cancelling). Nothing is written — not the state, the checkpoint, a
            // completion record or the remote script — and SafeCompleteAsync is not involved: the owner keeps running alone. If that owner is in fact dead,
            // the reaper recovers the task once its lease goes stale and resumes it, so dropping the delivery here loses nothing.
            Log.Warning("[Deploy] Task {TaskId} is already owned by {Owner}; duplicate delivery suppressed", ex.ServerTaskId, ex.LeaseOwner);
        }
        catch (ConcurrencySlotOccupiedException ex)
        {
            // Lost the environment slot in the TOCTOU window between the free-slot check above
            // and LoadTaskPhase's atomic →Executing claim — a peer pod's active task held it and
            // the ux_server_task_active_per_tag unique index rejected this claim. Re-enqueue (the
            // task stays Pending, or Paused if this was a resume) instead of failing: never
            // overlapped, never lost. No completion record is written — the deployment has not
            // started.
            Log.Information("[Deploy] Task {TaskId} lost concurrency slot at claim (tag: {Tag}); re-enqueuing", serverTaskId, ex.ConcurrencyTag);
            await RequeueForConcurrencySlotAsync(serverTaskId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (!timeoutCts.IsCancellationRequested && !registryCts.IsCancellationRequested && !ct.IsCancellationRequested
            && TargetCatchClassifier.IsTransientInfraFailure(ex))
        {
            // A transient infra failure (Halibut RPC drop after the library's
            // retries, or an unreachable agent) pauses the
            // deployment instead of failing it: the in-flight script pointer is
            // preserved (the strategy clears it only on a definitive observation),
            // so a resume re-attaches to the still-running script rather than
            // re-dispatching a duplicate. We do NOT rethrow — Paused is a clean,
            // expected outcome. This is unconditional (no opt-out): failing fast on
            // a transient blip would just discard already-completed progress and
            // risk a duplicate run, which has no legitimate use case.
            //
            // The cancel/timeout guard preserves the established precedence: a
            // user-cancel (registryCts/ct) or a wall-clock timeout (timeoutCts)
            // that races a transient RPC drop must NOT be reclassified as a
            // transient pause — cancel/timeout win, so the exception falls through
            // to their handlers (or the generic failure path).
            await SafeCompleteAsync(ctx, () => completion.OnTransientPauseAsync(ctx, ex, CancellationToken.None), DeploymentOutcome.Paused, new DeploymentPausedEvent(new DeploymentEventContext()));
        }
        catch (Exception ex)
        {
            // The user's cancel wins over whatever ended the run (e.g. a pause write refused because the row is already Cancelling): resolving a
            // Cancelling row as Failed would end the user's cancel Failed and leave the agent scripts running.
            if (await IsUserCancelPersistedAsync(serverTaskId).ConfigureAwait(false))
            {
                Log.Information(ex, "[Deploy] Task {TaskId} ended with an error but the user had cancelled it; completing the cancel", serverTaskId);

                await SafeCompleteAsync(ctx, () => completion.OnCancelledAsync(ctx, CancellationToken.None), DeploymentOutcome.Cancelled, new DeploymentCancelledEvent(new DeploymentEventContext()));

                return;
            }

            await SafeCompleteAsync(ctx, () => completion.OnFailureAsync(ctx, ex, CancellationToken.None), DeploymentOutcome.Failed, new DeploymentFailedEvent(new DeploymentEventContext { Exception = ex }));
            throw;
        }
        finally
        {
            leaseLostLink?.Dispose();

            if (cancelWatch != null) await cancelWatch.DisposeAsync().ConfigureAwait(false);

            registry.Unregister(serverTaskId, registryCts);

            if (ctx.Lease != null) await ctx.Lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>How long the shutdown-vs-cancel row read may take; the read is async and off any cancellation callback.</summary>
    internal static readonly TimeSpan ExternalCancelProbeTimeout = TimeSpan.FromSeconds(5);

    // The external (Hangfire) token fired. It means one of two things: the host is shutting down, or the user cancelled a task running on a pod
    // that is not the one that served the cancel (Hangfire aborts the deleted job's token there). Only the row can say which: Cancelling is a user
    // cancel. Read here, in the async catch, never on the cancellation callback thread. Unreadable stays a shutdown (the established behaviour).
    private async Task<bool> IsUserCancelPersistedAsync(int serverTaskId)
    {
        try
        {
            using var probeCts = new CancellationTokenSource(ExternalCancelProbeTimeout);

            var task = await serverTaskDataProvider.GetServerTaskByIdNoTrackingAsync(serverTaskId, probeCts.Token).ConfigureAwait(false);

            return task != null && string.Equals(task.State, TaskState.Cancelling, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Deploy] Could not read task {TaskId} to tell a user cancel from a host shutdown; treating it as a shutdown", serverTaskId);

            return false;
        }
    }

    // This run only becomes the task's registered cancel target once it holds the lease: a duplicate delivery that the claim fences out must
    // never displace (and so never disable user-cancel or the cancel watcher for) the live run that owns the task. A run promotes itself at most once,
    // and never after it lost its lease: a takeover run that promoted meanwhile owns the entry, and a later phase of the older run must not take it back.
    private bool PromoteOnceClaimed(DeploymentTaskContext ctx, CancellationTokenSource registryCts)
    {
        if (ctx.Lease == null || ctx.Lease.IsLost) return false;

        registry.Promote(ctx.ServerTaskId, registryCts);

        return true;
    }

    // Only a pipeline that holds the task's lease (the claim fenced out any live owner) watches for a cross-pod cancel: a duplicate delivery of a
    // task another pod is running must never be cancelled — and so complete the task — on that pod's behalf. The signal is the same registry cancel
    // a same-pod cancel uses (this run's own source), so user-cancel precedence, the remote CancelScript and Cancelling → Cancelled are identical for both.
    // It cancels this run's source, never whatever the registry holds for the task id: a different run of the task may hold it, and the watch is one-shot.
    private IAsyncDisposable StartCancelWatchOnceClaimed(DeploymentTaskContext ctx, CancellationTokenSource registryCts)
    {
        if (cancelWatcher == null || ctx.Lease == null) return null;

        return cancelWatcher.Start(ctx.ServerTaskId, registryCts.Cancel);
    }

    // The run only watches for losing the lease once it holds one (after the claim); a lease that was already lost by then stops the run at once.
    private static IDisposable StopWhenLeaseLost(DeploymentTaskContext ctx, CancellationTokenSource leaseLostCts)
    {
        if (ctx.Lease == null) return null;

        return ctx.Lease.LostToken.Register(leaseLostCts.Cancel);
    }

    private static bool HasLostLease(DeploymentTaskContext ctx) => ctx.Lease is { IsLost: true };

    /// <summary>
    /// Whether an in-flight remote script must be cancelled on the agent when the run is interrupted:
    /// on every interruption EXCEPT a recognised pause, so any cancellation source not listed here
    /// (e.g. a required step's fail-fast peer cancellation, whose task then Fails) keeps the legacy
    /// cancel behaviour instead of silently orphaning the script. A pause — the task keeps its in-flight
    /// pointer for resume — is: not user-cancelled AND (a resumable deployment timeout fired OR the
    /// external job token (host shutdown) fired OR a step suspended the task for an interruption), or a
    /// lost lease (whoever owns the task now decides what happens to its scripts, even if the user also cancelled). Reads the source flags (set before any linked token's
    /// callbacks run), never a linked token, so the observer cannot see its own cancellation before the
    /// decision flips; <paramref name="externalCt"/> is a source token, not linked, so it is race-free too.
    /// </summary>
    private RemoteScriptCancelDecision BuildRemoteScriptCancelDecision(DeploymentTaskContext ctx, CancellationTokenSource registryCts, CancellationTokenSource timeoutCts, CancellationTokenSource leaseLostCts, CancellationToken externalCt)
    {
        bool IsPausing() => leaseLostCts.IsCancellationRequested || (!registryCts.IsCancellationRequested && ((TimeoutResumable && timeoutCts.IsCancellationRequested) || externalCt.IsCancellationRequested || ctx.Suspended != null));

        return () => !IsPausing();
    }

    /// <summary>
    /// The external job token fired and the user did not cancel: the job host is shutting down. A user
    /// cancel always wins when both are signalled (the task is then Cancelling and ends Cancelled).
    /// </summary>
    private static bool IsHostShutdown(CancellationTokenSource registryCts, CancellationToken externalCt)
        => externalCt.IsCancellationRequested && !registryCts.IsCancellationRequested;

    // The reaper already recovered this task (paused it, or completed its cancel): whatever this process was about to record would overwrite that
    // decision (a Paused task flipped to Failed, its checkpoint deleted), so the outcome is left as the reaper wrote it.
    private static bool IsLeaseLost(DeploymentTaskContext ctx)
    {
        if (ctx.Lease is not { IsLost: true }) return false;

        Log.Warning("[Deploy] Task {TaskId} lost its lease while running (recovered by the reaper or taken over); not recording an outcome, leaving the task state as recovered", ctx.ServerTaskId);

        return true;
    }

    // Writes the outcome, then announces what was written. The announcement (lifecycle event → audit history, task log, activity node) is the intended one
    // only when the write landed as intended; otherwise it is the outcome that was actually written (a racing user cancel ends Cancelled and is announced
    // Cancelled), and nothing at all when this run recorded nothing (the task belongs to another run, which announces its own outcome). Before the write,
    // DeploymentCompletingEvent lets the task log commit every buffered line (with a provisional line naming the outcome being recorded).
    private async Task CompleteAsync(Func<Task<DeploymentOutcome>> write, DeploymentOutcome intended, DeploymentLifecycleEvent announcement, CancellationToken ct)
    {
        await AnnounceCompletingAsync(announcement).ConfigureAwait(false);

        var outcome = await write().ConfigureAwait(false);

        var actual = outcome == intended ? announcement : AnnouncementOf(outcome);

        if (actual != null) await lifecycle.EmitAsync(actual, ct).ConfigureAwait(false);
    }

    // Best effort, on its own budget, unlinked from the write's: the flush is pod-wide and may be slow, and the outcome is written whatever happens to
    // the lines before it. A handler that ignores its token is not waited for past the budget either.
    private async Task AnnounceCompletingAsync(DeploymentLifecycleEvent announcement)
    {
        using var budget = new CancellationTokenSource(CompletingBudget);

        try
        {
            await lifecycle.EmitAsync(new DeploymentCompletingEvent(announcement), budget.Token).WaitAsync(CompletingBudget).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Deploy] Could not commit the lines before the {Announcement} state write", announcement.GetType().Name);
        }
    }

    private static DeploymentLifecycleEvent AnnouncementOf(DeploymentOutcome outcome) => outcome switch
    {
        DeploymentOutcome.Succeeded => new DeploymentSucceededEvent(new DeploymentEventContext()),
        DeploymentOutcome.Failed => new DeploymentFailedEvent(new DeploymentEventContext()),
        DeploymentOutcome.Cancelled => new DeploymentCancelledEvent(new DeploymentEventContext()),
        DeploymentOutcome.Paused => new DeploymentPausedEvent(new DeploymentEventContext()),
        _ => null
    };

    // The catch paths' form of CompleteAsync: a failed write or announcement is logged, never thrown, so it cannot replace the outcome the catch decided on.
    // A failed write announces nothing — there is no persisted outcome to announce.
    private async Task SafeCompleteAsync(DeploymentTaskContext ctx, Func<Task<DeploymentOutcome>> write, DeploymentOutcome intended, DeploymentLifecycleEvent announcement)
    {
        if (IsLeaseLost(ctx)) return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(CompletionTimeoutSeconds));

        try
        {
            await CompleteAsync(write, intended, announcement, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Deploy] Failed to complete task {TaskId} state transition or announce it", ctx.ServerTaskId);
        }
    }

    private enum SlotDecision { Proceed, SlotBusy, AlreadyResolved }

    // One read decides the cold-path outcome: (a) AlreadyResolved if the task is terminal —
    // covers a re-dispatched job whose task was cancelled while it sat re-enqueued, so it
    // short-circuits instead of trying an illegal Cancelled→Executing claim — or was imported
    // from Octopus (read-only history, never executed even when its original state was
    // non-terminal); (b) SlotBusy if
    // another ACTIVE task (Executing/Paused/Cancelling) holds the same tag's slot; (c) Proceed
    // otherwise. A false negative on (b) under a race is harmless — LoadTaskPhase's atomic claim
    // (the unique index) still rejects an overlapping →Executing and re-enqueues. An untagged
    // task is never slot-blocked.
    private async Task<SlotDecision> EvaluateSlotAsync(int serverTaskId, CancellationToken ct)
    {
        var task = await serverTaskDataProvider.GetServerTaskByIdNoTrackingAsync(serverTaskId, ct).ConfigureAwait(false);

        if (task == null) return SlotDecision.Proceed;

        if (TaskState.IsTerminal(task.State)) return SlotDecision.AlreadyResolved;

        if (await serverTaskDataProvider.IsImportedAsync(serverTaskId, ct).ConfigureAwait(false)) return SlotDecision.AlreadyResolved;

        if (string.IsNullOrEmpty(task.ConcurrencyTag)) return SlotDecision.Proceed;

        return await serverTaskDataProvider.HasActiveTaskWithTagAsync(task.ConcurrencyTag, serverTaskId, ct).ConfigureAwait(false)
            ? SlotDecision.SlotBusy
            : SlotDecision.Proceed;
    }

    // Re-dispatch the still-Pending (or Paused, on resume) task after a short delay so any pod
    // can retry the slot once the occupant finishes. Replaces the legacy in-process "wait up to
    // 300s then proceed anyway" poll: the worker is freed immediately and the deployment is never
    // run while the slot is held. The new job id is persisted to task.JobId so a subsequent
    // cancel targets THIS scheduled job rather than the already-finished original.
    private async Task RequeueForConcurrencySlotAsync(int serverTaskId, CancellationToken ct)
    {
        Log.Information("[Deploy] Task {TaskId} waiting for concurrency slot; re-enqueuing in {Delay}s", serverTaskId, ConcurrencyRequeueDelay.TotalSeconds);

        var jobId = backgroundJobClient.Schedule<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(serverTaskId, CancellationToken.None), ConcurrencyRequeueDelay);

        if (!string.IsNullOrEmpty(jobId))
            await serverTaskDataProvider.SetJobIdAsync(serverTaskId, jobId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Parses the operator-supplied deployment timeout (in minutes). Blank,
    /// non-integer, or non-positive input falls back to the historical
    /// <see cref="DefaultDeploymentTimeoutMinutes"/> default so a typo'd env var
    /// can never disable the safety timer or crash construction. Pure + static
    /// (internal, surfaced to the unit suite via InternalsVisibleTo) so the full
    /// input matrix is testable without the pipeline.
    /// </summary>
    internal static TimeSpan ParseDeploymentTimeout(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DefaultDeploymentTimeout;

        if (!int.TryParse(raw.Trim(), out var minutes) || minutes <= 0)
        {
            Log.Warning(
                "{EnvVar}='{RawValue}' is not a valid positive integer (minutes); falling back to default {Default} min.",
                DeploymentTimeoutMinutesEnvVar, raw, DefaultDeploymentTimeoutMinutes);
            return DefaultDeploymentTimeout;
        }

        return TimeSpan.FromMinutes(minutes);
    }

    internal static TimeSpan ResolveDeploymentTimeout()
        => ParseDeploymentTimeout(Environment.GetEnvironmentVariable(DeploymentTimeoutMinutesEnvVar));

    /// <summary>
    /// Parses the operator-supplied resumable-timeout flag. The safe default is
    /// <c>true</c> (pause + preserve checkpoint on timeout) — only an explicit
    /// falsey token (<c>false</c>/<c>0</c>/<c>no</c>/<c>off</c>, case-insensitive,
    /// surrounding whitespace tolerated) opts back into fail-fast. Anything
    /// unrecognised falls back to the safe resumable default so a typo can never
    /// silently throw away a deployment's progress. Pure + static (surfaced to
    /// the unit suite via InternalsVisibleTo) so the full input matrix is
    /// testable without the pipeline.
    /// </summary>
    internal static bool ParseTimeoutResumable(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DefaultDeploymentTimeoutResumable;

        var value = raw.Trim();

        if (value.Equals("false", StringComparison.OrdinalIgnoreCase) || value == "0"
            || value.Equals("no", StringComparison.OrdinalIgnoreCase) || value.Equals("off", StringComparison.OrdinalIgnoreCase))
            return false;

        return DefaultDeploymentTimeoutResumable;
    }

    private static bool ResolveTimeoutResumable()
        => ParseTimeoutResumable(Environment.GetEnvironmentVariable(DeploymentTimeoutResumableEnvVar));
}
