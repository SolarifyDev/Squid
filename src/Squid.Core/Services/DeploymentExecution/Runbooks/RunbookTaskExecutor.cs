using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.ServerTask.Cancel;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Core.Services.DeploymentExecution.Pipeline;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Machines;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Snapshots;

namespace Squid.Core.Services.DeploymentExecution.Runbooks;

/// <summary>
/// Executes the deliberately narrow first Runbook path. This worker never creates
/// a Release or Deployment and never enters the deployment pipeline.
/// </summary>
public sealed class RunbookTaskExecutor(
    IRunbookRunDataProvider runbookRunDataProvider,
    IRunbookPublicationDataProvider publicationDataProvider,
    IProjectDataProvider projects,
    IEnvironmentDataProvider environments,
    IMachineDataProvider machineDataProvider,
    ITransportRegistry transportRegistry,
    IEndpointContextBuilder endpointContextBuilder,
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
        try
        {
            var runbook = await runbooks.GetRunbookByIdAndProjectAsync(run.RunbookId, run.ProjectId, cancellationToken).ConfigureAwait(false);
            if (runbook == null || runbook.SpaceId != run.SpaceId || !runbook.AllowsEnvironment(run.EnvironmentId))
                throw new InvalidOperationException("This environment is no longer allowed by the Runbook settings.");

            var project = await projects.GetProjectByIdAsync(run.ProjectId, cancellationToken).ConfigureAwait(false);
            var environment = await environments.GetEnvironmentByIdAsync(run.EnvironmentId, cancellationToken).ConfigureAwait(false);
            if (project?.SpaceId != run.SpaceId || environment?.SpaceId != run.SpaceId)
                throw new InvalidOperationException("The Runbook project or environment no longer exists in this space.");

            var published = await publicationDataProvider
                .GetPublishedDataAsync(run.RunbookId, run.SnapshotId, cancellationToken)
                .ConfigureAwait(false);

            if (published?.Process == null)
                throw new InvalidOperationException("The pinned Runbook snapshot is unavailable.");

            RunbookPublicationValidator.EnsureSupported(published.Process);

            var machines = await machineDataProvider
                .GetMachinesInSpaceInListOrderAsync(run.SpaceId, cancellationToken)
                .ConfigureAwait(false);

            var actions = published.Process.StepSnapshots
                .Where(step => !step.IsDisabled)
                .OrderBy(step => step.StepOrder)
                .SelectMany(step => step.ActionSnapshots
                    .Where(action => !action.IsDisabled)
                    .OrderBy(action => action.ActionOrder)
                    .Select(action => (Step: step, Action: action)))
                .ToList();

            if (actions.Count == 0)
                throw new InvalidOperationException("The pinned Runbook snapshot has no enabled actions.");

            await checkpoints.EnsureExistsAsync(serverTaskId, deploymentId: null, cancellationToken).ConfigureAwait(false);

            var sequence = 0L;
            foreach (var pair in actions)
            {
                var targets = RunbookTargetEligibility
                    .FindTargets(machines, run.SpaceId, run.EnvironmentId, pair.Step, pair.Action)
                    .OrderBy(machine => machine.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(machine => machine.Id)
                    .ToList();

                if (targets.Count == 0)
                    throw new InvalidOperationException($"No eligible Tentacle target was found for action '{pair.Action.Name}'.");

                foreach (var machine in targets)
                {
                    var result = await ExecuteScriptAsync(
                            run.Task,
                            machine,
                            pair.Step,
                            pair.Action,
                            owner,
                        async (lines, ct) =>
                        {
                            var entries = lines.Select(line => new ServerTaskLogWriteEntry
                            {
                                SequenceNumber = ++sequence,
                                Category = line.IsStdErr ? ServerTaskLogCategory.Error : ServerTaskLogCategory.Info,
                                MessageText = line.Text,
                                Source = "Runbook"
                            }).ToList();
                            await serverTaskService.AddLogsAsync(serverTaskId, entries, ct).ConfigureAwait(false);
                        },
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (!result.OutputStreamed)
                        sequence = await WriteResultLogsAsync(run.Task.Id, result, sequence, cancellationToken).ConfigureAwait(false);

                    if (!result.Success)
                        throw new InvalidOperationException(result.BuildErrorSummary());
                }
            }

            await serverTaskService
                .TransitionStateAsync(serverTaskId, TaskState.Executing, TaskState.Success, owner, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (lease.IsLost) return; // The lease reaper owns recovery and any outstanding tickets.

            using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = completion.Token;
            var stopped = await scripts.TryCancelAllAsync(serverTaskId, ct).ConfigureAwait(false);
            var message = exception is OperationCanceledException || cancellationToken.IsCancellationRequested
                ? "Runbook execution was interrupted. The task will not be replayed."
                : exception.Message;
            if (!stopped)
            {
                Log.Warning("[Runbook] Task {TaskId} left active for recovery: Tentacle has not confirmed the script stopped", serverTaskId);
                return; // The lease reaper retries with the slot and ledger still held.
            }

            if (!await runbookRunDataProvider.FailExecutionAsync(serverTaskId, owner, message, ct).ConfigureAwait(false))
            {
                var task = await tasks.GetServerTaskByIdNoTrackingAsync(serverTaskId, ct).ConfigureAwait(false);
                if (task?.State != TaskState.Cancelling || task.LeaseOwner != owner) return;
                await serverTaskService.TransitionStateAsync(serverTaskId, TaskState.Cancelling, TaskState.Cancelled, owner, ct).ConfigureAwait(false);
            }
        }

        await checkpoints.DeleteAsync(serverTaskId, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<ScriptExecutionResult> ExecuteScriptAsync(
        ServerTask task,
        Machine machine,
        DeploymentStepSnapshotDataDto step,
        DeploymentActionSnapshotDataDto action,
        string owner,
        ScriptOutputSink outputSink,
        CancellationToken cancellationToken)
    {
        var style = CommunicationStyleParser.Parse(machine.Endpoint);
        var transport = transportRegistry.Resolve(style);
        if (transport == null)
            throw new InvalidOperationException($"The '{style}' transport for machine '{machine.Name}' is unavailable.");

        var endpoint = await endpointContextBuilder
            .BuildAsync(machine, transport.Variables, cancellationToken)
            .ConfigureAwait(false);

        var current = await tasks.GetServerTaskByIdNoTrackingAsync(task.Id, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (current?.State != TaskState.Executing || current.LeaseOwner != owner)
            throw new InvalidOperationException("The Runbook task is no longer executing.");

        var variables = transport.Variables.ContributeVariables(endpoint);
        var masker = new SensitiveValueMasker(variables.Where(v => v.IsSensitive).Select(v => v.Value));
        return await transport.Strategy.ExecuteScriptAsync(new ScriptExecutionRequest
        {
            Machine = machine,
            EndpointContext = endpoint,
            Variables = variables,
            Masker = masker,
            OutputSink = (lines, ct) => outputSink(lines.Select(line => line with { Text = masker.Mask(line.Text) }).ToList(), ct),
            ScriptBody = action.Properties[SpecialVariables.Action.ScriptBody],
            Syntax = ScriptSyntax.Bash,
            ExecutionMode = ExecutionMode.DirectScript,
            ContextPreparationPolicy = ContextPreparationPolicy.Apply,
            PayloadKind = PayloadKind.None,
            ActionType = SpecialVariables.ActionTypes.Script,
            StepName = step.Name,
            ActionName = action.Name,
            StepId = step.Id,
            ActionId = action.Id,
            ServerTaskId = task.Id,
            // The worker cancels the persisted ticket and checks the agent's response before completing the task.
            ShouldCancelRemoteScript = () => false,
            RetainTicketOnTimeout = true
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<long> WriteResultLogsAsync(
        int taskId,
        ScriptExecutionResult result,
        long sequence,
        CancellationToken cancellationToken)
    {
        var stderr = result.StderrLines.ToHashSet(StringComparer.Ordinal);
        var entries = result.LogLines.Select(line => new ServerTaskLogWriteEntry
        {
            SequenceNumber = ++sequence,
            Category = stderr.Contains(line) ? ServerTaskLogCategory.Error : ServerTaskLogCategory.Info,
            MessageText = line,
            Source = "Runbook"
        }).ToList();

        await serverTaskService.AddLogsAsync(taskId, entries, cancellationToken).ConfigureAwait(false);
        return sequence;
    }
}
