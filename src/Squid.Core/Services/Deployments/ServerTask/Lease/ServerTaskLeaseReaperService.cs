using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Settings.ServerTask;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ServerTask;

namespace Squid.Core.Services.Deployments.ServerTask.Lease;

public interface IServerTaskLeaseReaperService : IScopedDependency
{
    /// <summary>Attempts recovery for the oldest batch of stale tasks and reports how many this call recovered.</summary>
    Task<int> ReapStaleAsync(CancellationToken ct = default);
}

/// <summary>
/// A running task renews its lease; one whose renewal stopped lost its process. Executing is paused, not failed — its checkpoint stays
/// so the task resumes where it stopped — and Cancelling, whose cancel was already requested, is completed as Cancelled. Paused needs no live
/// owner and is never touched, nor is a task that was never leased: with no proof its owner died (an older server's task during a rolling
/// upgrade, or a row from before leases) it is not ours to take, so the reaper only ever recovers what a lease-aware process stopped renewing.
/// Every recovery is a compare-and-swap on state, owner and staleness, so a renewal that lands first wins and the reaper no-ops.
/// A paused task whose server stopped is then resumed automatically (the redelivery of its job, which the lease fence may already have dropped, would have
/// done the same), at most <see cref="ServerTaskLeaseOptions.MaxAutoResumes"/> times per task so a deployment that kills its server cannot loop forever.
/// Runbooks do not resume. Their active slot is held until any recorded Tentacle scripts are confirmed stopped.
/// </summary>
public sealed class ServerTaskLeaseReaperService : IServerTaskLeaseReaperService
{
    internal const string LogSource = "ServerTaskLeaseReaper";
    private static readonly TimeSpan StrictStopRecoveryTimeout = TimeSpan.FromSeconds(90);

    private readonly IServerTaskLeaseDataProvider _leases;
    private readonly IServerTaskService _serverTaskService;
    private readonly IDeploymentCheckpointService _checkpointService;
    private readonly IDeploymentInterruptionService _interruptionService;
    private readonly IInFlightScriptCanceller _scriptCanceller;
    private readonly IServerTaskControlService _controlService;
    private readonly ServerTaskLeaseOptions _options;
    private readonly IServerTaskLeaseKeeper _keeper;
    private readonly IRunbookRunDataProvider _runs;
    private readonly IDeploymentLogWriter _logWriter;
    private readonly ILifetimeScope _scope;

    public ServerTaskLeaseReaperService(IServerTaskLeaseDataProvider leases, IServerTaskService serverTaskService, IDeploymentCheckpointService checkpointService, IDeploymentInterruptionService interruptionService, ServerTaskSetting setting, ILifetimeScope scope, IInFlightScriptCanceller scriptCanceller = null, IServerTaskControlService controlService = null, IServerTaskLeaseKeeper keeper = null, IRunbookRunDataProvider runs = null, IDeploymentLogWriter logWriter = null)
        : this(leases, serverTaskService, checkpointService, interruptionService, ServerTaskLeaseOptions.From(setting), scriptCanceller, controlService, keeper, runs, logWriter, scope)
    {
    }

    internal ServerTaskLeaseReaperService(IServerTaskLeaseDataProvider leases, IServerTaskService serverTaskService, IDeploymentCheckpointService checkpointService, IDeploymentInterruptionService interruptionService, ServerTaskLeaseOptions options, IInFlightScriptCanceller scriptCanceller = null, IServerTaskControlService controlService = null, IServerTaskLeaseKeeper keeper = null, IRunbookRunDataProvider runs = null, IDeploymentLogWriter logWriter = null, ILifetimeScope scope = null)
    {
        _controlService = controlService;
        _leases = leases;
        _serverTaskService = serverTaskService;
        _checkpointService = checkpointService;
        _interruptionService = interruptionService;
        _scriptCanceller = scriptCanceller;
        _options = options;
        _keeper = keeper;
        _runs = runs;
        _logWriter = logWriter;
        _scope = scope;
    }

    public async Task<int> ReapStaleAsync(CancellationToken ct = default)
    {
        var stale = await _leases.GetStaleAsync(_options.Stale, ServerTaskLeaseOptions.ReaperBatchSize, ct).ConfigureAwait(false);
        var recovered = 0;

        if (_scope == null)
        {
            foreach (var task in stale)
                recovered += await TryRecoverAsync(task, ct).ConfigureAwait(false) ? 1 : 0;
        }
        else
        {
            // Remote stop confirmation can be slow. Each concurrent recovery owns its own EF context.
            await Parallel.ForEachAsync(stale, new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = ServerTaskLeaseOptions.ReaperMaxParallelRecoveries
            }, async (task, token) =>
            {
                await using var taskScope = _scope.BeginLifetimeScope();
                var reaper = taskScope.Resolve<ServerTaskLeaseReaperService>();
                if (await reaper.TryRecoverAsync(task, token).ConfigureAwait(false))
                    Interlocked.Increment(ref recovered);
            }).ConfigureAwait(false);
        }

        if (_runs != null)
        {
            try
            {
                await _runs.PruneSettledCheckpointsAsync(DateTimeOffset.UtcNow - _options.Stale,
                    ServerTaskLeaseOptions.ReaperBatchSize, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Warning(ex, "[Lease] Could not clean up settled Runbook checkpoints; the next sweep will retry");
            }
        }

        return recovered;
    }

    /// <summary>The state a task with a stale lease is recovered to, or null when it is not recovered (Paused, terminal, anything else).</summary>
    internal static string RecoveryTarget(string state) => state switch
    {
        TaskState.Executing => TaskState.Paused,
        TaskState.Cancelling => TaskState.Cancelled,
        _ => null
    };

    // One task failing (a DB blip, a bad row) must not stop the rest of the sweep from recovering theirs.
    private async Task<bool> TryRecoverAsync(StaleServerTask task, CancellationToken ct)
    {
        var target = RecoveryTarget(task.State);

        if (target == null) return false;

        try
        {
            var policy = ServerTaskExecutionPolicy.ForTaskType(task.ServerTaskType);
            if (policy.RequireVerifiedStopProof)
                return await ConfirmAndRecoverAsync(task, ct).ConfigureAwait(false);

            if (await _leases.RecoverAsync(task, target, _options.Stale, ct).ConfigureAwait(false) == 0) return false;

            await AfterRecoveredAsync(task, target, ct).ConfigureAwait(false);

            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Error(ex, "[Lease] Failed to recover task {TaskId} with a stale lease (state {State})", task.Id, task.State);

            return false;
        }
    }

    private async Task<bool> ConfirmAndRecoverAsync(StaleServerTask task, CancellationToken ct)
    {
        if (_keeper == null || _scriptCanceller == null || _runs == null)
            throw new InvalidOperationException("Strict stop-proof recovery requires the lease keeper, script canceller, and runbook run provider.");

        // Keep the active slot until the agent confirms the stop. ClaimRunning elects one reaper across pods.
        var owner = ServerTaskLeaseOwner.NewRun();
        if (await _leases.ClaimRunningAsync(task.Id, owner, _options.Stale, ct).ConfigureAwait(false) == 0) return false;

        var recovered = false;
        var leaseLost = false;
        try
        {
            await using var lease = _keeper.Start(task.Id, owner);
            try
            {
                using var completion = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.LostToken);
                completion.CancelAfter(StrictStopRecoveryTimeout);
                var stopped = await _scriptCanceller.TryCancelAllAndClearAsync(task.Id, completion.Token).ConfigureAwait(false);
                if (!stopped) return false;

                const string message = "Runbook worker stopped reporting. The script outcome is unknown and the task will not be replayed.";
                // Both writes check the current state and lease. A cancel requested while
                // waiting for the agent can still finish during this sweep.
                if (!await _runs.FailExecutionAsync(task.Id, owner, message, completion.Token).ConfigureAwait(false))
                    await _serverTaskService.TransitionStateAsync(task.Id, TaskState.Cancelling, TaskState.Cancelled, owner, completion.Token).ConfigureAwait(false);

                recovered = true;

                await _checkpointService.DeleteAsync(task.Id, CancellationToken.None).ConfigureAwait(false);
                if (_logWriter != null) await _logWriter.TryCloseRunningNodesAsync(task.Id).ConfigureAwait(false);
                return true;
            }
            finally
            {
                leaseLost = lease.IsLost;
            }
        }
        finally
        {
            // Dispose the lease first so no background renewal races the backdate. If recovery did not
            // complete and we still hold the claim, make it immediately stale so the next sweep retries
            // promptly instead of hiding the task for a full stale window.
            if (!recovered && !leaseLost)
            {
                try
                {
                    await _leases.ReleaseStaleClaimAsync(task.Id, owner, _options.Stale, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[Lease] Could not release stale claim for task {TaskId}; it will become eligible again after the stale window", task.Id);
                }
            }
        }
    }

    // The recovery is already committed; the bookkeeping around it is best effort and never undoes it.
    private async Task AfterRecoveredAsync(StaleServerTask task, string target, CancellationToken ct)
    {
        Log.Warning("[Lease] Task {TaskId} was {State} but its lease (owner {Owner}) stopped renewing; recovered to {Target}", task.Id, task.State, task.LeaseOwner, target);

        if (target == TaskState.Cancelled) await ReleaseCancelledAsync(task.Id, ct).ConfigureAwait(false);

        var resume = target == TaskState.Paused ? await DecideAutoResumeAsync(task, ct).ConfigureAwait(false) : AutoResume.NotApplicable;

        await WriteLogAsync(task, target, resume, ct).ConfigureAwait(false);

        if (resume == AutoResume.Requested) await RequestResumeAsync(task, ct).ConfigureAwait(false);
    }

    private async Task ReleaseCancelledAsync(int taskId, CancellationToken ct)
    {
        try
        {
            await _interruptionService.CancelPendingInterruptionsAsync(taskId, ct).ConfigureAwait(false);

            // The dead owner can no longer cancel the agent script it was running, and the checkpoint deleted next is the only record of its ticket.
            if (_scriptCanceller != null) await _scriptCanceller.CancelAllAsync(taskId, ct).ConfigureAwait(false);

            await _checkpointService.DeleteAsync(taskId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "[Lease] Failed to release interruptions/checkpoint of recovered cancelled task {TaskId}", taskId);
        }
    }

    internal enum AutoResume { NotApplicable, Requested, LimitReached, Disabled }

    // The log lines the reaper wrote before this recovery are the count of earlier recoveries of the task: no extra column, and a task an operator resumed
    // by hand keeps its history, so one that keeps stopping its server eventually waits for a human.
    private async Task<AutoResume> DecideAutoResumeAsync(StaleServerTask task, CancellationToken ct)
    {
        if (_controlService == null) return AutoResume.NotApplicable;

        if (_options.MaxAutoResumes == 0) return AutoResume.Disabled;

        try
        {
            var earlier = await _leases.CountLogsFromSourceAsync(task.Id, LogSource, ct).ConfigureAwait(false);

            return earlier < _options.MaxAutoResumes ? AutoResume.Requested : AutoResume.LimitReached;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "[Lease] Could not count earlier recoveries of task {TaskId}; leaving it Paused for an operator", task.Id);

            return AutoResume.LimitReached;
        }
    }

    // Best effort: the recovery is committed, and a task that is not resumed here is still Paused with its checkpoint for an operator.
    private async Task RequestResumeAsync(StaleServerTask task, CancellationToken ct)
    {
        try
        {
            await _controlService.TryAutoResumeAsync(task.Id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "[Lease] Failed to resume recovered task {TaskId} automatically; it stays Paused", task.Id);
        }
    }

    private async Task WriteLogAsync(StaleServerTask task, string target, AutoResume resume, CancellationToken ct)
    {
        try
        {
            var sequence = await _leases.GetMaxLogSequenceAsync(task.Id, ct).ConfigureAwait(false) + 1;

            await _serverTaskService.AddLogAsync(task.Id, sequence, ServerTaskLogCategory.Warning, Describe(task, target, resume), LogSource, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "[Lease] Failed to write the recovery log line for task {TaskId}", task.Id);
        }
    }

    internal static string Describe(StaleServerTask task, string target, AutoResume resume = AutoResume.NotApplicable) => target == TaskState.Paused
        ? $"The server running this task (owner {task.LeaseOwner}) stopped responding, so the task was paused. {DescribeResume(resume)}"
        : $"The server running this task (owner {task.LeaseOwner}) stopped responding after cancellation was requested, so the task was marked Cancelled.";

    private static string DescribeResume(AutoResume resume) => resume switch
    {
        AutoResume.Requested => "Its progress is saved and it is being resumed automatically from the last checkpoint.",
        AutoResume.LimitReached => "Its progress is saved, but it was already resumed automatically after earlier stops, so resume it manually to continue from the last checkpoint.",
        AutoResume.Disabled => "Its progress is saved, and automatic resume is turned off, so resume it manually to continue from the last checkpoint.",
        _ => "Its progress is saved: resume it to continue from the last checkpoint."
    };
}
