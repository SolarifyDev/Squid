using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.ServerTask.Cancel;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Core.Services.DeploymentExecution.Pipeline;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Machines;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Snapshots;

namespace Squid.Core.Services.DeploymentExecution.Runbooks;

/// <summary>
/// Owns Runbook task delivery and completion. Published actions execute through the shared process phases.
/// </summary>
public sealed class RunbookTaskExecutor(
    IRunbookRunDataProvider runbookRunDataProvider,
    IRunbookPublicationDataProvider publicationDataProvider,
    IProjectDataProvider projects,
    IEnvironmentDataProvider environments,
    IMachineDataProvider machineDataProvider,
    PrepareTargetsPhase prepareTargets,
    ExecuteStepsPhase executeSteps,
    IDeploymentLifecycle lifecycle,
    IDeploymentLogWriter logWriter,
    IServerTaskService serverTaskService,
    IRunbookDataProvider runbooks,
    IServerTaskDataProvider tasks,
    IServerTaskLeaseKeeper leases,
    ITaskCancellationRegistry registry,
    IServerTaskCancelWatcher cancelWatcher,
    IDeploymentCheckpointService checkpoints,
    IInFlightScriptCanceller scripts,
    ISquidBackgroundJobClient jobs) : IRunbookTaskExecutor
{
    public async Task ProcessAsync(int serverTaskId, CancellationToken cancellationToken)
    {
        var run = await runbookRunDataProvider
            .GetByServerTaskIdAsync(serverTaskId, cancellationToken)
            .ConfigureAwait(false);

        if (run?.Task == null || !string.Equals(run.Task.ServerTaskType, RunbookTaskTypes.Runbook, StringComparison.OrdinalIgnoreCase))
            return;

        if (run.Task.State != TaskState.Pending) return;
        var owner = ServerTaskLeaseOwner.NewRun();
        try
        {
            await serverTaskService.TransitionStateAsync(serverTaskId, TaskState.Pending, TaskState.Executing, owner, cancellationToken).ConfigureAwait(false);
        }
        catch (ServerTaskStateTransitionException)
        {
            return; // A duplicate delivery or a pending cancellation won the claim.
        }
        catch (ConcurrencySlotOccupiedException)
        {
            await RequeueAsync(serverTaskId, cancellationToken).ConfigureAwait(false);
            return;
        }

        var userCancel = registry.Register(serverTaskId);
        try
        {
            registry.Promote(serverTaskId, userCancel);
            await using var lease = leases.Start(serverTaskId, owner);
            await using var watch = cancelWatcher.Start(serverTaskId, () => registry.TryCancel(serverTaskId));
            using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, userCancel.Token, lease.LostToken);
            await ExecuteClaimedAsync(run, owner, lease, execution.Token).ConfigureAwait(false);
        }
        finally
        {
            registry.Unregister(serverTaskId, userCancel);
        }
    }

    private async Task RequeueAsync(int taskId, CancellationToken ct)
    {
        if ((await tasks.GetServerTaskByIdNoTrackingAsync(taskId, ct).ConfigureAwait(false))?.State != TaskState.Pending) return;

        var jobId = jobs.Schedule<IRunbookTaskExecutor>(
            executor => executor.ProcessAsync(taskId, CancellationToken.None), DeploymentPipelineRunner.ConcurrencyRequeueDelay);
        if (string.IsNullOrEmpty(jobId))
            await tasks.FailPendingRunbookDispatchAsync(taskId, "The Runbook job could not be rescheduled.", ct).ConfigureAwait(false);
        else
            await tasks.SetJobIdAsync(taskId, jobId, ct).ConfigureAwait(false);
    }

    private async Task ExecuteClaimedAsync(RunbookRun run, string owner, IServerTaskLease lease, CancellationToken cancellationToken)
    {
        var serverTaskId = run.ServerTaskId;
        var lifecycleStarted = false;
        try
        {
            var context = await LoadExecutionContextAsync(run, owner, cancellationToken).ConfigureAwait(false);
            lifecycle.Initialize(context);
            lifecycleStarted = true;
            await lifecycle.EmitAsync(new DeploymentStartingEvent(new DeploymentEventContext()), cancellationToken).ConfigureAwait(false);

            await prepareTargets.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
            await executeSteps.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            if (context.FailureEncountered) throw new InvalidOperationException("One or more Runbook actions failed.");

            await serverTaskService
                .TransitionStateAsync(serverTaskId, TaskState.Executing, TaskState.Success, owner, cancellationToken)
                .ConfigureAwait(false);

            await AnnounceOutcomeAsync(new DeploymentSucceededEvent(new DeploymentEventContext())).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (lease.IsLost) return; // The lease reaper owns recovery and any outstanding tickets.

            using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = completion.Token;
            var stopped = await scripts.TryCancelAllAndClearAsync(serverTaskId, ct).ConfigureAwait(false);
            var message = exception is OperationCanceledException || cancellationToken.IsCancellationRequested
                ? "Runbook execution was interrupted. The task will not be replayed."
                : exception.Message;
            if (!stopped)
            {
                Log.Warning("[Runbook] Task {TaskId} left active for recovery: Tentacle has not confirmed the script stopped", serverTaskId);
                return; // The lease reaper retries with the slot and ledger still held.
            }

            DeploymentLifecycleEvent outcome;
            if (await runbookRunDataProvider.FailExecutionAsync(serverTaskId, owner, message, ct).ConfigureAwait(false))
                outcome = new DeploymentFailedEvent(new DeploymentEventContext { Error = message });
            else
            {
                var task = await tasks.GetServerTaskByIdNoTrackingAsync(serverTaskId, ct).ConfigureAwait(false);
                if (task?.State != TaskState.Cancelling || task.LeaseOwner != owner) return;
                await serverTaskService.TransitionStateAsync(serverTaskId, TaskState.Cancelling, TaskState.Cancelled, owner, ct).ConfigureAwait(false);
                outcome = new DeploymentCancelledEvent(new DeploymentEventContext());
            }

            if (lifecycleStarted)
            {
                await AnnounceOutcomeAsync(outcome).ConfigureAwait(false);
                await logWriter.TryCloseRunningNodesAsync(serverTaskId).ConfigureAwait(false);
            }
        }

        await checkpoints.DeleteAsync(serverTaskId, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<DeploymentTaskContext> LoadExecutionContextAsync(RunbookRun run, string owner, CancellationToken ct)
    {
        var runbook = await runbooks.GetRunbookByIdAndProjectAsync(run.RunbookId, run.ProjectId, ct).ConfigureAwait(false);
        if (runbook == null || runbook.SpaceId != run.SpaceId || !runbook.AllowsEnvironment(run.EnvironmentId))
            throw new InvalidOperationException("This environment is no longer allowed by the Runbook settings.");

        var project = await projects.GetProjectByIdAsync(run.ProjectId, ct).ConfigureAwait(false);
        var environment = await environments.GetEnvironmentByIdAsync(run.EnvironmentId, ct).ConfigureAwait(false);
        if (project?.SpaceId != run.SpaceId || environment?.SpaceId != run.SpaceId)
            throw new InvalidOperationException("The Runbook project or environment no longer exists in this space.");

        var published = await publicationDataProvider.GetPublishedDataAsync(run.RunbookId, run.SnapshotId, ct).ConfigureAwait(false);
        if (published?.Process == null)
            throw new InvalidOperationException("The pinned Runbook snapshot is unavailable.");

        RunbookPublicationValidator.EnsureSupported(published.Process);

        var machines = await machineDataProvider.GetMachinesInSpaceInListOrderAsync(run.SpaceId, ct).ConfigureAwait(false);

        // Existing snapshots complete each action on all its targets before starting the next.
        // Assign unique execution order while preserving the original step/action IDs for tickets.
        var steps = new List<DeploymentStepDto>();
        var requiredTargets = new Dictionary<int, HashSet<int>>();
        foreach (var (step, action) in RunbookTargetEligibility.GetEnabledActions(published.Process))
        {
            var order = steps.Count + 1;
            steps.Add(ProcessSnapshotStepConverter.ConvertStep(run.SnapshotId, step, order, [action]));
            requiredTargets.Add(order, RunbookTargetEligibility.FindTargets(machines, run.SpaceId, run.EnvironmentId, step, action)
                .Select(machine => machine.Id).ToHashSet());
        }

        var targetIds = requiredTargets.Values.SelectMany(ids => ids).ToHashSet();
        return new DeploymentTaskContext
        {
            ServerTaskId = run.ServerTaskId,
            Task = run.Task,
            Project = project,
            Environment = environment,
            TaskDisplayName = $"Run Runbook {runbook.Name} version {published.Snapshot.Version} in {environment.Name}",
            ProcessSnapshot = new DeploymentProcessSnapshotDto
            {
                Id = run.SnapshotId,
                OriginalProcessId = runbook.ProcessId,
                Version = published.Snapshot.Version,
                Data = published.Process
            },
            Steps = steps,
            Variables = [],
            AllTargets = machines.Where(machine => targetIds.Contains(machine.Id))
                .OrderBy(machine => machine.Name, StringComparer.OrdinalIgnoreCase).ThenBy(machine => machine.Id).ToList(),
            RequiredTargetsByStepOrder = requiredTargets,
            TargetParallelismOverride = 1,
            LeaseOwner = owner,
            RequireDispatchTicket = true,
            PersistBatchProgress = false,
            ExpandScriptBodyVariables = false,
            ShouldCancelRemoteScript = () => false // Completion confirms remote stop using the persisted ticket.
        };
    }

    private async Task AnnounceOutcomeAsync(DeploymentLifecycleEvent outcome)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await lifecycle.EmitAsync(outcome, timeout.Token).ConfigureAwait(false);
    }
}
