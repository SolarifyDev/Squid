using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Pipeline;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Cancel;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Security;
using Squid.Core.Services.Spaces;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.DeploymentExecution.Runbooks;

/// <summary>
/// Owns Runbook task delivery and completion. Published actions execute through the shared
/// target preparation, setup announcement, planning, and step execution phases.
///
/// <para><b>Variable resolution (Phase 1)</b>: Runbooks resolve live Library, Project, and
/// Runbook variable sets at run time rather than snapshotting variable values at publish time.</para>
/// </summary>
public sealed class RunbookTaskExecutor(
    IRunbookRunDataProvider runbookRunDataProvider,
    IRunbookPublicationDataProvider publicationDataProvider,
    IProjectDataProvider projects,
    IEnvironmentDataProvider environments,
    IMachineDataProvider machineDataProvider,
    IDeploymentVariableResolver variableResolver,
    ITransportRegistry transportRegistry,
    IActionHandlerRegistry actionHandlerRegistry,
    Lazy<IAtRestSecretProtector> secretProtector,
    PrepareTargetsPhase prepareTargets,
    AnnounceSetupPhase announceSetup,
    PlanDeploymentPhase planDeployment,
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
    ISquidBackgroundJobClient jobs,
    ISpaceDataProvider spaces) : IRunbookTaskExecutor
{
    internal TimeSpan ExecutionTimeout { get; init; } = DeploymentPipelineRunner.ResolveDeploymentTimeout();
    internal TimeSpan CleanupTimeout { get; init; } = TimeSpan.FromSeconds(90);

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
            await using var watch = cancelWatcher.Start(serverTaskId, () => userCancel.Cancel());
            using var timeoutCts = new CancellationTokenSource(ExecutionTimeout);
            using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, userCancel.Token, lease.LostToken, timeoutCts.Token);
            await ExecuteClaimedAsync(run, owner, lease, timeoutCts.Token, execution.Token).ConfigureAwait(false);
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

    private async Task ExecuteClaimedAsync(
        RunbookRun run,
        string owner,
        IServerTaskLease lease,
        CancellationToken timeoutToken,
        CancellationToken cancellationToken)
    {
        var serverTaskId = run.ServerTaskId;
        var lifecycleStarted = false;
        var succeeded = false;
        DeploymentTaskContext context = null;
        try
        {
            context = await LoadExecutionContextAsync(run, owner, cancellationToken).ConfigureAwait(false);
            lifecycle.Initialize(context);

            // Prepare targets before announcing setup so sensitive endpoint credentials
            // and resolved variables are both present when the masker initializes.
            await prepareTargets.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
            await announceSetup.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
            lifecycleStarted = true;

            await planDeployment.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
            await executeSteps.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            if (context.FailureEncountered) throw new InvalidOperationException("One or more Runbook actions failed.");

            await serverTaskService
                .TransitionStateAsync(serverTaskId, TaskState.Executing, TaskState.Success, owner, cancellationToken)
                .ConfigureAwait(false);
            succeeded = true;
        }
        catch (Exception exception)
        {
            if (lease.IsLost || lease.LostToken.IsCancellationRequested) return; // The lease reaper owns recovery and any outstanding tickets.

            using var completion = CancellationTokenSource.CreateLinkedTokenSource(lease.LostToken);
            completion.CancelAfter(CleanupTimeout);
            var ct = completion.Token;
            try
            {
                var stopped = await scripts.TryCancelAllAndClearAsync(serverTaskId, ct).ConfigureAwait(false);
                if (lease.IsLost || lease.LostToken.IsCancellationRequested) return;

                var rawMessage = timeoutToken.IsCancellationRequested
                    ? "Runbook execution timed out."
                    : exception is OperationCanceledException || cancellationToken.IsCancellationRequested
                        ? "Runbook execution was interrupted. The task will not be replayed."
                        : exception.Message;
                var message = MaskFailureMessage(context, rawMessage);
                if (!stopped)
                {
                    Log.Warning("[Runbook] Task {TaskId} left active for recovery: agent has not confirmed the script stopped", serverTaskId);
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
                    try
                    {
                        await AnnounceOutcomeAsync(outcome).ConfigureAwait(false);
                        await logWriter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "[Runbook] Failed to announce failure/cancellation outcome for task {TaskId}", serverTaskId);
                    }
                    finally
                    {
                        await logWriter.TryCloseRunningNodesAsync(serverTaskId).ConfigureAwait(false);
                    }
                }
                else
                {
                    await PersistPreSetupFailureLogAsync(serverTaskId, outcome, message).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (lease.IsLost || lease.LostToken.IsCancellationRequested)
            {
                return; // The lease was lost during cleanup; the reaper owns recovery.
            }
            catch (OperationCanceledException) when (completion.IsCancellationRequested)
            {
                Log.Warning("[Runbook] Task {TaskId} cleanup timed out after {TimeoutSeconds:0}s; leaving active for lease reaper recovery",
                    serverTaskId, CleanupTimeout.TotalSeconds);
                return;
            }
        }

        if (succeeded && lifecycleStarted)
        {
            try
            {
                await AnnounceOutcomeAsync(new DeploymentSucceededEvent(new DeploymentEventContext())).ConfigureAwait(false);
                await logWriter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Runbook] Failed to announce success outcome for task {TaskId}", serverTaskId);
                await logWriter.TryCloseRunningNodesAsync(serverTaskId).ConfigureAwait(false);
            }
        }

        await checkpoints.DeleteAsync(serverTaskId, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<DeploymentTaskContext> LoadExecutionContextAsync(RunbookRun run, string owner, CancellationToken ct)
    {
        var space = await spaces.GetByIdAsync(run.SpaceId, ct).ConfigureAwait(false);
        if (space == null)
            throw new InvalidOperationException("The Runbook space no longer exists.");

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

        RunbookPublicationValidator.EnsureSupported(published.Process, actionHandlerRegistry);

        var processSnapshot = new DeploymentProcessSnapshotDto
        {
            Id = run.SnapshotId,
            OriginalProcessId = runbook.ProcessId,
            Version = published.Snapshot.Version,
            Data = published.Process
        };

        var steps = ProcessSnapshotStepConverter.Convert(processSnapshot);
        foreach (var step in steps) StepRoleMatcher.NormalizeRunbookRoles(step);
        SecretActionProperties.Unprotect(
            steps.SelectMany(s => s.Actions ?? []).SelectMany(a => a.Properties ?? []),
            secretProtector);

        var variables = await ResolveVariablesAsync(project, environment, runbook, published.Snapshot.Id, published.Snapshot.Version, ct)
            .ConfigureAwait(false);

        var isServerOnly = RunOnServerEvaluator.IsEntireDeploymentServerOnly(steps, actionHandlerRegistry.ResolveScope);
        var allTargets = new List<Machine>();
        List<Machine> excludedByHealth = null;

        if (!isServerOnly)
        {
            var machines = await machineDataProvider.GetMachinesInSpaceInListOrderAsync(run.SpaceId, ct).ConfigureAwait(false);
            var targetIds = new HashSet<int>();

            foreach (var (step, action) in RunbookTargetEligibility.GetEnabledActions(published.Process))
            {
                if (!RunbookTargetEligibility.AppliesToEnvironment(action, run.EnvironmentId)
                    || RunbookTargetEligibility.IsServerOrStepLevel(step, action, actionHandlerRegistry))
                {
                    continue;
                }

                var actionTargets = RunbookTargetEligibility
                    .FindTargets(machines, run.SpaceId, run.EnvironmentId, step, action, transportRegistry)
                    .ToList();

                if (actionTargets.Count == 0)
                    throw new InvalidOperationException($"No eligible target was found for '{action.Name}' in step '{step.Name}' (environment '{environment.Name}').");

                foreach (var machine in actionTargets)
                    targetIds.Add(machine.Id);
            }

            allTargets = machines
                .Where(machine => targetIds.Contains(machine.Id))
                .OrderBy(machine => machine.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(machine => machine.Id)
                .ToList();

            var skipped = RunbookTargetEligibility.FindExcludedByHealth(
                machines, run.SpaceId, run.EnvironmentId, published.Process, transportRegistry, actionHandlerRegistry);
            if (skipped.Count > 0)
                excludedByHealth = skipped;
        }

        return new DeploymentTaskContext
        {
            ServerTaskId = run.ServerTaskId,
            Task = run.Task,
            Project = project,
            Environment = environment,
            TaskDisplayName = $"Run Runbook {runbook.Name} version {published.Snapshot.Version} in {environment.Name}",
            ProcessSnapshot = processSnapshot,
            Steps = steps,
            Variables = variables,
            AllTargets = allTargets,
            ExcludedByHealthTargets = excludedByHealth,
            IsServerOnlyDeployment = isServerOnly,
            LeaseOwner = owner,
            RequireDispatchTicket = true,
            ApplyActionMachineRoles = true,
            RequireStrictStopProof = true,
            PersistBatchProgress = false,
            ShouldCancelRemoteScript = () => false // Completion confirms remote stop using the persisted ticket.
        };
    }

    private async Task<List<VariableDto>> ResolveVariablesAsync(
        Persistence.Entities.Deployments.Project project,
        Persistence.Entities.Deployments.Environment environment,
        Runbook runbook,
        int snapshotId,
        int snapshotVersion,
        CancellationToken ct)
    {
        var variables = await variableResolver.ResolveRunbookVariablesAsync(project, runbook, ct).ConfigureAwait(false);

        variables.Add(new VariableDto { Name = SpecialVariables.Project.Id, Value = project.Id.ToString() });
        variables.Add(new VariableDto { Name = SpecialVariables.Project.Name, Value = project.Name ?? string.Empty });
        variables.Add(new VariableDto { Name = SpecialVariables.Environment.Id, Value = environment.Id.ToString() });
        variables.Add(new VariableDto { Name = SpecialVariables.Environment.Name, Value = environment.Name ?? string.Empty });
        variables.Add(new VariableDto { Name = SpecialVariables.Runbook.Id, Value = runbook.Id.ToString() });
        variables.Add(new VariableDto { Name = SpecialVariables.Runbook.Name, Value = runbook.Name ?? string.Empty });
        variables.Add(new VariableDto { Name = SpecialVariables.Runbook.SnapshotId, Value = snapshotId.ToString() });
        variables.Add(new VariableDto { Name = SpecialVariables.Runbook.SnapshotVersion, Value = snapshotVersion.ToString() });

        return variables;
    }

    private static string MaskFailureMessage(DeploymentTaskContext context, string message)
    {
        if (string.IsNullOrEmpty(message) || context == null) return message;

        var secrets = new List<string>();
        if (context.Variables != null)
            secrets.AddRange(context.Variables.Where(v => v.IsSensitive && !string.IsNullOrEmpty(v.Value)).Select(v => v.Value));
        secrets.AddRange(context.CapturedSensitiveValues.Where(v => !string.IsNullOrEmpty(v)));
        if (context.AllTargetsContext != null)
        {
            foreach (var target in context.AllTargetsContext)
            {
                if (target.EndpointVariables != null)
                    secrets.AddRange(target.EndpointVariables.Where(v => v.IsSensitive && !string.IsNullOrEmpty(v.Value)).Select(v => v.Value));
            }
        }
        if (context.Steps != null)
        {
            foreach (var prop in context.Steps.SelectMany(s => s.Actions ?? []).SelectMany(a => a.Properties ?? []))
            {
                if (prop == null
                    || !SecretActionProperties.IsSecret(prop.PropertyName)
                    || string.IsNullOrWhiteSpace(prop.PropertyValue)
                    || SecretActionProperties.LooksEncrypted(prop.PropertyValue)
                    || SecretActionProperties.HoldsNoSecret(prop.PropertyValue))
                {
                    continue;
                }

                secrets.AddRange(Lifecycle.Handlers.DeploymentActivityLogger.ExtractActionPropertySecrets(prop.PropertyValue));
            }
        }

        return secrets.Count == 0 ? message : new SensitiveValueMasker(secrets).Mask(message);
    }

    private async Task AnnounceOutcomeAsync(DeploymentLifecycleEvent outcome)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await lifecycle.EmitAsync(outcome, timeout.Token).ConfigureAwait(false);
    }

    private async Task PersistPreSetupFailureLogAsync(int serverTaskId, DeploymentLifecycleEvent outcome, string message)
    {
        try
        {
            using var logTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var logCt = logTimeout.Token;
            var lastSeq = await logWriter.GetLastLogSequenceAsync(serverTaskId, logCt).ConfigureAwait(false);
            var isCancelled = outcome is DeploymentCancelledEvent;
            var category = isCancelled ? ServerTaskLogCategory.Warning : ServerTaskLogCategory.Error;
            var text = isCancelled
                ? "Task was cancelled"
                : string.IsNullOrWhiteSpace(message) ? "Runbook execution failed before setup completed." : message;

            await logWriter.AddLogAsync(
                serverTaskId,
                lastSeq + 1,
                category,
                text,
                CurrentUsers.InternalUser.DisplayName,
                null,
                DateTimeOffset.UtcNow,
                logCt).ConfigureAwait(false);
            await logWriter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            await logWriter.TryCloseRunningNodesAsync(serverTaskId).ConfigureAwait(false);
        }
        catch (Exception logEx)
        {
            Log.Warning(logEx, "[Runbook] Failed to persist pre-setup failure log for task {TaskId}", serverTaskId);
        }
    }
}
