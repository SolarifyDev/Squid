using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;

namespace Squid.Core.Services.Deployments.ServerTask;

public interface IServerTaskControlService : IScopedDependency
{
    Task CancelTaskAsync(int serverTaskId, CancellationToken ct = default);
    Task CancelRunbookTaskAsync(int serverTaskId, CancellationToken ct = default);
    Task ForceCancelStuckTaskAsync(int serverTaskId, CancellationToken ct = default);
    Task ResumeTaskAsync(int serverTaskId, CancellationToken ct = default);
    Task TryAutoResumeAsync(int serverTaskId, CancellationToken ct = default);
}

public class ServerTaskControlService(
    IServerTaskDataProvider serverTaskDataProvider,
    IServerTaskService serverTaskService,
    ITaskCancellationRegistry cancellationRegistry,
    IDeploymentInterruptionService interruptionService,
    IDeploymentCheckpointService checkpointService,
    ISquidBackgroundJobClient backgroundJobClient,
    IInFlightScriptCanceller inFlightScriptCanceller = null,
    IAuthorizationService authorization = null,
    ICurrentUser currentUser = null,
    IDeploymentLogWriter logWriter = null,
    IAppSetupMaintenance appSetups = null) : IServerTaskControlService
{
    internal static readonly TimeSpan ForceCancelStuckGracePeriod = TimeSpan.FromSeconds(60);

    // The Runbook command resolves ownership and authorizes against the persisted run before calling here.
    public async Task CancelRunbookTaskAsync(int serverTaskId, CancellationToken ct = default)
    {
        while (true)
        {
            var task = await serverTaskDataProvider.GetServerTaskByIdNoTrackingAsync(serverTaskId, ct).ConfigureAwait(false);
            if (task == null || !string.Equals(task.ServerTaskType, RunbookTaskTypes.Runbook, StringComparison.OrdinalIgnoreCase))
                throw new ServerTaskNotFoundException(serverTaskId);

            if (task.State is TaskState.Cancelling or TaskState.Cancelled) return;

            try
            {
                switch (task.State)
                {
                    case TaskState.Pending:
                        await CancelPendingTaskAsync(task, ct).ConfigureAwait(false);
                        return;
                    case TaskState.Executing:
                        if (task.LeaseOwner == null)
                            throw new RunbookConflictException("runbook.legacy_execution",
                                "This Runbook was started by an older worker and cannot be cancelled safely through Squid.");
                        await CancelExecutingTaskAsync(task, ct).ConfigureAwait(false);
                        return;
                }
            }
            catch (ServerTaskStateTransitionException ex) when (ex.FromState != task.State)
            {
                // Claim, completion and another cancel can win between the read and CAS.
                continue;
            }

            throw new ServerTaskStateTransitionException(task.State, TaskState.Cancelled);
        }
    }

    public async Task CancelTaskAsync(int serverTaskId, CancellationToken ct = default)
    {
        await EnsureNotImportedAsync(serverTaskId, ct).ConfigureAwait(false);

        var task = await serverTaskDataProvider.GetServerTaskByIdAsync(serverTaskId, ct).ConfigureAwait(false);

        if (task == null)
            throw new ServerTaskNotFoundException(serverTaskId);

        EnsureSupportedTaskType(task);

        if (TaskState.IsTerminal(task.State))
            throw new ServerTaskStateTransitionException(task.State, TaskState.Cancelled);

        if (string.Equals(task.State, TaskState.Cancelling, StringComparison.OrdinalIgnoreCase)) return;

        if (string.Equals(task.State, TaskState.Pending, StringComparison.OrdinalIgnoreCase))
        {
            await CancelPendingTaskAsync(task, ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(task.State, TaskState.Executing, StringComparison.OrdinalIgnoreCase))
        {
            await CancelExecutingTaskAsync(task, ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(task.State, TaskState.Paused, StringComparison.OrdinalIgnoreCase))
        {
            await CancelPausedTaskAsync(task, ct).ConfigureAwait(false);
            return;
        }
    }

    /// <summary>
    /// Escape hatch for a task stuck in <see cref="TaskState.Cancelling"/>. Normal cancellation
    /// only requests cancellation; if the worker or remote script never completes, Cancelling
    /// keeps occupying the environment slot forever. This path is deliberately narrow: only
    /// Cancelling is eligible, and only after the grace period so ordinary cancellation can
    /// finish first.
    /// </summary>
    public async Task ForceCancelStuckTaskAsync(int serverTaskId, CancellationToken ct = default)
    {
        await EnsureNotImportedAsync(serverTaskId, ct).ConfigureAwait(false);

        var task = await serverTaskDataProvider.GetServerTaskByIdAsync(serverTaskId, ct).ConfigureAwait(false);

        if (task == null)
            throw new ServerTaskNotFoundException(serverTaskId);

        var policy = ServerTaskExecutionPolicy.ForTaskType(task.ServerTaskType);
        if (policy.RequireAdminForForceCancel)
        {
            if (currentUser?.IsInternal != true)
            {
                if (currentUser?.Id is not int userId || authorization == null)
                    throw new PermissionDeniedException(Permission.AdministerSystem, "Force-cancelling this task requires a system administrator.");

                await authorization.EnsurePermissionAsync(new PermissionCheckRequest
                {
                    UserId = userId,
                    Permission = Permission.AdministerSystem
                }, ct).ConfigureAwait(false);
            }
        }

        var isLegacyUnleasedStrictTask = policy.RequireVerifiedStopProof
            && string.Equals(task.State, TaskState.Executing, StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(task.LeaseOwner);

        if (!string.Equals(task.State, TaskState.Cancelling, StringComparison.OrdinalIgnoreCase) && !isLegacyUnleasedStrictTask)
        {
            if (!policy.AllowGenericTaskMutations)
                EnsureSupportedTaskType(task);

            throw new ServerTaskStateTransitionException(task.State, TaskState.Cancelled);
        }

        var age = DateTimeOffset.UtcNow - task.LastModifiedDate;
        if (age < ForceCancelStuckGracePeriod)
            throw new InvalidOperationException(
                $"Task {serverTaskId} has been {task.State} for only {Math.Max(0, (int)age.TotalSeconds)}s; " +
                $"wait at least {ForceCancelStuckGracePeriod.TotalSeconds:F0}s before forcing completion.");

        if (isLegacyUnleasedStrictTask)
        {
            await serverTaskService.TransitionStateAsync(
                task.Id,
                TaskState.Executing,
                TaskState.Cancelling,
                ct).ConfigureAwait(false);
        }

        await serverTaskService.TransitionStateAsync(
            task.Id,
            TaskState.Cancelling,
            TaskState.Cancelled,
            ct).ConfigureAwait(false);
        await ContinueAppSetupAsync(task.Id, ct).ConfigureAwait(false);

        if (policy.RequireVerifiedStopProof)
        {
            cancellationRegistry.TryCancel(task.Id);
            if (!string.IsNullOrEmpty(task.JobId))
                backgroundJobClient.DeleteJob(task.JobId);

            var checkpoint = await checkpointService.LoadAsync(task.Id, CancellationToken.None).ConfigureAwait(false);
            var inFlight = checkpoint?.InFlightScriptsJson;
            Log.Warning("User {UserId} force-cancelled Runbook task {TaskId} after {AgeSeconds}s; the remote script outcome is unknown (inFlightScripts={InFlightScripts})",
                currentUser?.Id, task.Id, (long)age.TotalSeconds, string.IsNullOrWhiteSpace(inFlight) ? "[]" : inFlight);
            await serverTaskDataProvider.SetErrorMessageAsync(task.Id, "The Runbook was force-cancelled. The remote script outcome is unknown.",
                CancellationToken.None).ConfigureAwait(false);
            if (logWriter != null) await logWriter.TryCloseRunningNodesAsync(task.Id).ConfigureAwait(false);
            await checkpointService.DeleteAsync(task.Id, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await interruptionService.CancelPendingInterruptionsAsync(task.Id, ct).ConfigureAwait(false);
        await CancelInFlightScriptsAsync(task.Id, ct).ConfigureAwait(false);
        await checkpointService.DeleteAsync(task.Id, ct).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(task.JobId))
            backgroundJobClient.DeleteJob(task.JobId);

        Log.Warning(
            "Force-cancelled stuck task {TaskId} after {AgeSeconds}s in Cancelling; released its concurrency slot",
            task.Id,
            (long)age.TotalSeconds);
    }

    /// <summary>
    /// Operator-initiated resume of a paused deployment (e.g. one paused by the
    /// timeout-resumable path). Unlike <see cref="TryAutoResumeAsync"/>, which
    /// silently no-ops on an ineligible task because it fires opportunistically
    /// after an interruption response, this is an explicit request and surfaces
    /// every precondition failure as a typed exception so the API can return an
    /// actionable error instead of a misleading 200. A task awaiting a manual
    /// interruption must be resumed by submitting that interruption — not here.
    /// </summary>
    public async Task ResumeTaskAsync(int serverTaskId, CancellationToken ct = default)
    {
        await EnsureNotImportedAsync(serverTaskId, ct).ConfigureAwait(false);

        var task = await serverTaskDataProvider.GetServerTaskByIdAsync(serverTaskId, ct).ConfigureAwait(false);

        if (task == null)
            throw new ServerTaskNotFoundException(serverTaskId);

        EnsureSupportedTaskType(task);

        if (!string.Equals(task.State, TaskState.Paused, StringComparison.OrdinalIgnoreCase))
            throw new ServerTaskStateTransitionException(task.State, TaskState.Executing);

        if (task.HasPendingInterruptions)
            throw new ServerTaskAwaitingInterruptionException(serverTaskId);

        var jobId = await EnqueueResumeAsync(task, ct).ConfigureAwait(false);

        Log.Information("Manually resumed task {TaskId} with new job {JobId}", serverTaskId, jobId);
    }

    public async Task TryAutoResumeAsync(int serverTaskId, CancellationToken ct = default)
    {
        if (await serverTaskDataProvider.IsImportedAsync(serverTaskId, ct).ConfigureAwait(false)) return;

        var task = await serverTaskDataProvider.GetServerTaskByIdAsync(serverTaskId, ct).ConfigureAwait(false);

        if (task == null) return;
        if (!ServerTaskExecutionPolicy.ForTaskType(task.ServerTaskType).AllowResume) return;
        if (!string.Equals(task.State, TaskState.Paused, StringComparison.OrdinalIgnoreCase)) return;
        if (task.HasPendingInterruptions) return;

        var jobId = await EnqueueResumeAsync(task, ct).ConfigureAwait(false);

        Log.Information("Auto-resumed task {TaskId} with new job {JobId}", serverTaskId, jobId);
    }

    // Imported Octopus history is read-only: even a non-terminal imported task (Executing, Pending, Cancelling) is a
    // record of another server's run, never something Squid may cancel or resume.
    private async Task EnsureNotImportedAsync(int serverTaskId, CancellationToken ct)
    {
        if (await serverTaskDataProvider.IsImportedAsync(serverTaskId, ct).ConfigureAwait(false))
            throw new ImportedServerTaskReadOnlyException(serverTaskId);
    }

    private static void EnsureSupportedTaskType(Persistence.Entities.Deployments.ServerTask task)
    {
        if (!ServerTaskExecutionPolicy.ForTaskType(task.ServerTaskType).AllowGenericTaskMutations)
            throw new RunbookTaskOperationNotSupportedException(task.Id, "Task mutation");
    }

    private async Task<string> EnqueueResumeAsync(Persistence.Entities.Deployments.ServerTask task, CancellationToken ct)
    {
        var jobId = task.IsTriggerTask
            ? backgroundJobClient.Enqueue<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(task.Id, CancellationToken.None, true))
            : backgroundJobClient.Enqueue<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(task.Id, CancellationToken.None));

        if (!string.IsNullOrEmpty(jobId))
            await serverTaskDataProvider.ReplaceJobIdAsync(task.Id, task.JobId, jobId, ct).ConfigureAwait(false);

        return jobId;
    }

    private async Task CancelPendingTaskAsync(Persistence.Entities.Deployments.ServerTask task, CancellationToken ct)
    {
        await serverTaskService.TransitionStateAsync(task.Id, TaskState.Pending, TaskState.Cancelled, ct).ConfigureAwait(false);
        await ContinueAppSetupAsync(task.Id, ct).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(task.JobId))
            backgroundJobClient.DeleteJob(task.JobId);

        Log.Information("Cancelled pending task {TaskId}", task.Id);
    }

    private async Task CancelExecutingTaskAsync(Persistence.Entities.Deployments.ServerTask task, CancellationToken ct)
    {
        await serverTaskService.TransitionStateAsync(task.Id, TaskState.Executing, TaskState.Cancelling, ct).ConfigureAwait(false);

        cancellationRegistry.TryCancel(task.Id);

        if (!string.IsNullOrEmpty(task.JobId))
            backgroundJobClient.DeleteJob(task.JobId);

        Log.Information("Cancelling executing task {TaskId}", task.Id);
    }

    private async Task CancelPausedTaskAsync(Persistence.Entities.Deployments.ServerTask task, CancellationToken ct)
    {
        await serverTaskService.TransitionStateAsync(task.Id, TaskState.Paused, TaskState.Cancelled, ct).ConfigureAwait(false);
        await ContinueAppSetupAsync(task.Id, ct).ConfigureAwait(false);

        await interruptionService.CancelPendingInterruptionsAsync(task.Id, ct).ConfigureAwait(false);
        await CancelInFlightScriptsAsync(task.Id, ct).ConfigureAwait(false);
        await checkpointService.DeleteAsync(task.Id, ct).ConfigureAwait(false);

        Log.Information("Cancelled paused task {TaskId}", task.Id);
    }

    // No pipeline runs a task that ends here, so nobody else announces the end to the app setup run that waits for it.
    private Task ContinueAppSetupAsync(int serverTaskId, CancellationToken ct) => appSetups?.ContinueAfterTaskAsync(serverTaskId, ct) ?? Task.CompletedTask;

    // A pause leaves the agent script running and its ticket on the checkpoint; the checkpoint is about to be deleted, so this is the last chance
    // to stop the script. Best effort and bounded inside the canceller — an unreachable agent never blocks the cancel.
    private async Task CancelInFlightScriptsAsync(int serverTaskId, CancellationToken ct)
    {
        if (inFlightScriptCanceller == null) return;

        await inFlightScriptCanceller.CancelAllAsync(serverTaskId, ct).ConfigureAwait(false);
    }
}
