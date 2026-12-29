using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Security;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Script;

namespace Squid.Core.Services.DeploymentExecution.Lifecycle.Handlers;

public sealed class DeploymentActivityLogger : DeploymentLifecycleHandlerBase
{
    private const string SystemSource = CurrentUsers.InternalUser.DisplayName;
    internal const int MaxLogWriteBatchSize = 500;
    private static readonly TimeSpan LogWriteTimeout = TimeSpan.FromSeconds(30);

    private long? _taskNodeId;
    private readonly IDeploymentLogWriter _logWriter;
    private readonly SemaphoreSlim _logWrites = new(1, 1);
    private readonly ILiveSignal _live;
    private readonly ConcurrentDictionary<int, long?> _stepNodes = new();
    private readonly ConcurrentDictionary<(int StepDisplayOrder, string MachineName, int ActionSortOrder), long?> _actionNodes = new();
    private readonly object _maskerLock = new();
    private readonly HashSet<string> _additionalSensitiveValues = new(StringComparer.Ordinal);
    private volatile SensitiveValueMasker _masker;

    private long? _committedSequence;
    private PendingLogWrite _pendingWrite;

    private sealed record PendingLogWrite(long LastSequence, IReadOnlyList<ScriptOutputLine> Lines)
    {
        public void Acknowledge(long throughSequence)
        {
            if (Lines == null || throughSequence > LastSequence) return;

            var firstSequence = LastSequence - Lines.Count + 1;
            for (var i = 0; i < Lines.Count && firstSequence + i <= throughSequence; i++)
                Lines[i].Committed = true;
        }
    }

    public DeploymentActivityLogger(IDeploymentLogWriter logWriter, ILiveSignal live = null)
    {
        _logWriter = logWriter;
        _live = live;
    }

    // === Deployment ===

    protected override async Task OnDeploymentStartingAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        InitializeSensitiveMasker();

        var projectName = string.IsNullOrWhiteSpace(Ctx.Project?.Name) ? $"Project {Ctx.Deployment?.ProjectId}" : Ctx.Project.Name;
        var releaseVersion = string.IsNullOrWhiteSpace(Ctx.Release?.Version) ? "Unknown" : Ctx.Release.Version;
        var environmentName = string.IsNullOrWhiteSpace(Ctx.Environment?.Name) ? $"Environment {Ctx.Deployment?.EnvironmentId}" : Ctx.Environment.Name;

        var nodeName = Ctx.TaskDisplayName ?? $"Deploy {projectName} release {releaseVersion} to {environmentName}";
        var node = await CreateActivityNodeAsync(null, nodeName, DeploymentActivityLogNodeType.Task, DeploymentActivityLogNodeStatus.Running, 0, ct).ConfigureAwait(false);
        _taskNodeId = node?.Id;

        await LogInfoAsync(Ctx.TaskDisplayName ?? $"Deploying {projectName} release {releaseVersion} to {environmentName}", SystemSource, ct).ConfigureAwait(false);
    }

    protected override async Task OnDeploymentResumingAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        InitializeSensitiveMasker();

        try
        {
            var nodes = await _logWriter.GetTreeByTaskIdAsync(Ctx.ServerTaskId, ct).ConfigureAwait(false);

            RestoreTaskNode(nodes);
            RestoreStepNodes(nodes);

            if (_taskNodeId != null)
                await UpdateActivityNodeStatusAsync(_taskNodeId, DeploymentActivityLogNodeStatus.Running, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Deploy] Failed to locate existing task node on resume for task {TaskId}", Ctx.ServerTaskId);
        }

        if (_taskNodeId == null)
        {
            Log.Warning("[Deploy] No existing task node found on resume for task {TaskId}, creating fallback", Ctx.ServerTaskId);
            var node = await CreateActivityNodeAsync(null, "Resumed deployment", DeploymentActivityLogNodeType.Task, DeploymentActivityLogNodeStatus.Running, 0, ct).ConfigureAwait(false);
            _taskNodeId = node?.Id;
        }

        await LogInfoAsync("Resuming deployment after interruption", SystemSource, ct).ConfigureAwait(false);
    }

    private void RestoreTaskNode(List<ActivityLog> nodes)
    {
        var taskNode = nodes?.FirstOrDefault(n => n.NodeType == DeploymentActivityLogNodeType.Task);
        if (taskNode != null) _taskNodeId = taskNode.Id;
    }

    private void RestoreStepNodes(List<ActivityLog> nodes)
    {
        if (nodes == null) return;

        foreach (var stepNode in nodes.Where(n => n.NodeType == DeploymentActivityLogNodeType.Step))
            _stepNodes.TryAdd(stepNode.SortOrder, stepNode.Id);
    }

    // Before the outcome's state write, every buffered line is committed, after a provisional line that says only what is being recorded: the run may
    // still record nothing (it lost its lease, the task is already finished, the write fails) or another outcome (a racing cancel). The definitive line
    // follows the write that recorded it, then the task node; a reader that sees the task finished waits for that node (ServerTaskProgressWaiter).
    protected override async Task OnDeploymentCompletingAsync(DeploymentLifecycleEvent announcement, CancellationToken ct)
    {
        await LogInfoAsync($"Recording the deployment outcome: {OutcomeNameOf(announcement)}", SystemSource, CancellationToken.None).ConfigureAwait(false);
        await FlushLogWriterAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static string OutcomeNameOf(DeploymentLifecycleEvent announcement) => announcement switch
    {
        DeploymentSucceededEvent => "Success",
        DeploymentFailedEvent => "Failed",
        DeploymentCancelledEvent => "Cancelled",
        DeploymentPausedEvent => "Paused",
        DeploymentTimedOutEvent => "Timed out",
        _ => announcement.GetType().Name
    };

    protected override async Task OnDeploymentSucceededAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        await LogInfoAsync(Ctx.TaskDisplayName == null ? "Deployment completed successfully" : "Task completed successfully", SystemSource, ct).ConfigureAwait(false);
        await FlushLogWriterAsync(ct).ConfigureAwait(false);
        await UpdateActivityNodeStatusAsync(_taskNodeId, DeploymentActivityLogNodeStatus.Success, ct).ConfigureAwait(false);
    }

    // The line and its flush come before the node: a finished task's node leaving Running is the sign its definitive line is stored.
    protected override async Task OnDeploymentFailedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        await LogErrorAsync(ctx.Exception?.Message ?? ctx.Error ?? "Unknown error", SystemSource, ct).ConfigureAwait(false);
        await FlushLogWriterAsync(ct).ConfigureAwait(false);
        await UpdateActivityNodeStatusAsync(_taskNodeId, DeploymentActivityLogNodeStatus.Failed, ct).ConfigureAwait(false);
    }

    // === Server-Only ===

    protected override Task OnServerOnlyDeploymentDetectedAsync(DeploymentEventContext ctx, CancellationToken ct)
        => LogInfoAsync("All steps configured to run on server — no target machines required", SystemSource, ct);

    protected override Task OnRunOnServerExecutingAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogInfoAsync($"Executing step \"{ctx.StepName}\" on server", SystemSource, ct, stepNodeId);
    }

    // === Target Preparation ===

    protected override Task OnTargetsResolvedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var names = string.Join(", ", ctx.Targets.Select(t => t.Name));

        return LogInfoAsync($"Found {ctx.Targets.Count} targets: {names}", SystemSource, ct);
    }

    protected override Task OnUnhealthyTargetsExcludedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var names = string.Join(", ", ctx.Targets.Select(t => $"{t.Name} ({t.HealthStatus})"));

        return LogWarningAsync($"Excluded {ctx.Targets.Count} unhealthy target(s) from deployment: {names}", SystemSource, ct);
    }

    protected override Task OnTargetPreparingAsync(DeploymentEventContext ctx, CancellationToken ct)
        => LogInfoAsync($"Preparing target: {ctx.MachineName} ({ctx.CommunicationStyle})", SystemSource, ct);

    protected override Task OnTargetTransportMissingAsync(DeploymentEventContext ctx, CancellationToken ct)
        => LogWarningAsync($"No transport resolved for target {ctx.MachineName} with style {ctx.CommunicationStyle}", SystemSource, ct);

    protected override async Task OnMachineConstraintsResolvedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var selection = DeploymentTargetFinder.ParseTargetSelection(Ctx.Deployment?.Json);

        if (!selection.HasConstraints) return;

        var machineNameById = Ctx.AllTargets.ToDictionary(m => m.Id, m => m.Name);

        if (selection.SpecificMachineIds.Count > 0)
        {
            var names = string.Join(", ", selection.SpecificMachineIds.Select(id => machineNameById.GetValueOrDefault(id, $"#{id}")).OrderBy(n => n));
            await LogInfoAsync($"Deploying only to these specifically included machines: {names}", SystemSource, ct).ConfigureAwait(false);

            var disabledMachines = Ctx.AllTargets.Where(m => selection.SpecificMachineIds.Contains(m.Id) && m.IsDisabled).ToList();

            if (disabledMachines.Count > 0)
            {
                var disabledNames = string.Join(", ", disabledMachines.Select(m => m.Name));
                await LogWarningAsync($"The following specifically included machine{(disabledMachines.Count > 1 ? "s are" : " is")} disabled and will not receive the deployment: {disabledNames}", SystemSource, ct).ConfigureAwait(false);
            }
        }

        if (selection.ExcludedMachineIds.Count > 0)
        {
            var names = string.Join(", ", selection.ExcludedMachineIds.Select(id => machineNameById.GetValueOrDefault(id, $"#{id}")).OrderBy(n => n));
            await LogInfoAsync($"These machines were specifically excluded from the deployment: {names}", SystemSource, ct).ConfigureAwait(false);
        }
    }

    // === Packages ===

    protected override async Task OnPackagesAcquiringAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var node = await CreateActivityNodeAsync(_taskNodeId, "Acquire packages", DeploymentActivityLogNodeType.Phase, DeploymentActivityLogNodeStatus.Running, 0, ct).ConfigureAwait(false);
        var nodeId = node?.Id;

        await LogInfoAsync("Acquiring packages", SystemSource, ct, nodeId).ConfigureAwait(false);

        var packages = ctx.Packages?.SelectedPackages ?? ctx.SelectedPackages;

        if (packages?.Count > 0)
        {
            foreach (var pkg in packages)
                await LogInfoAsync($"Package {pkg.ActionName} version {pkg.Version}", SystemSource, ct, nodeId).ConfigureAwait(false);

            await LogInfoAsync("All packages have been acquired", SystemSource, ct, nodeId).ConfigureAwait(false);
        }
        else
        {
            await LogInfoAsync("No packages to acquire", SystemSource, ct, nodeId).ConfigureAwait(false);
        }

        await UpdateActivityNodeStatusAsync(nodeId, DeploymentActivityLogNodeStatus.Success, ct).ConfigureAwait(false);
    }

    protected override async Task OnPackagesReleasedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var releaseSortOrder = (Ctx.Steps?.Max(s => s.StepOrder) ?? 0) + 1;
        var node = await CreateActivityNodeAsync(_taskNodeId, "Release packages", DeploymentActivityLogNodeType.Phase, DeploymentActivityLogNodeStatus.Running, releaseSortOrder, ct).ConfigureAwait(false);
        var nodeId = node?.Id;

        await LogInfoAsync("There are no packages to be released.", SystemSource, ct, nodeId).ConfigureAwait(false);
        await UpdateActivityNodeStatusAsync(nodeId, DeploymentActivityLogNodeStatus.Success, ct).ConfigureAwait(false);
    }

    // === Steps ===

    protected override async Task OnStepStartingAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        RefreshSensitiveMasker();

        if (_stepNodes.TryGetValue(ctx.StepDisplayOrder, out var existingId) && existingId != null)
        {
            await UpdateActivityNodeStatusAsync(existingId, DeploymentActivityLogNodeStatus.Running, ct).ConfigureAwait(false);
            return;
        }

        var stepActivityName = BuildStepActivityName(ctx.StepName, ctx.StepDisplayOrder, ctx.StepType);
        var node = await CreateActivityNodeAsync(_taskNodeId, stepActivityName, DeploymentActivityLogNodeType.Step, DeploymentActivityLogNodeStatus.Running, ctx.StepDisplayOrder, ct).ConfigureAwait(false);
        _stepNodes[ctx.StepDisplayOrder] = node?.Id;
    }

    protected override async Task OnStepNoMatchingTargetsAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);
        var rolesText = ctx.Roles?.Count > 0 ? string.Join(", ", ctx.Roles) : "unknown";
        var plural = ctx.Roles?.Count > 1;

        await LogWarningAsync($"Skipping this step as no machines were found in the role{(plural ? "s" : "")}: {rolesText}", SystemSource, ct, stepNodeId).ConfigureAwait(false);
        await UpdateActivityNodeStatusAsync(stepNodeId, DeploymentActivityLogNodeStatus.Success, ct).ConfigureAwait(false);
    }

    protected override Task OnStepSkippedOnTargetAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogInfoAsync(ctx.StepEligibility?.Message ?? $"Step skipped on {ctx.MachineName}", ctx.MachineName, ct, stepNodeId);
    }

    protected override Task OnStepConditionMetAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogInfoAsync(ctx.Message, SystemSource, ct, stepNodeId);
    }

    protected override Task OnStepExecutingOnTargetAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogInfoAsync($"Executing step \"{ctx.StepName}\" on {ctx.MachineName}", ctx.MachineName, ct, stepNodeId);
    }

    protected override async Task OnStepCompletedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        if (ctx.Skipped)
        {
            await LogInfoAsync($"Step \"{ctx.StepName}\" was skipped", SystemSource, ct, stepNodeId).ConfigureAwait(false);
            await UpdateActivityNodeStatusAsync(stepNodeId, DeploymentActivityLogNodeStatus.Skipped, ct).ConfigureAwait(false);
            return;
        }

        if (!ctx.Failed)
            await LogInfoAsync($"Step \"{ctx.StepName}\" completed successfully", SystemSource, ct, stepNodeId).ConfigureAwait(false);

        await UpdateActivityNodeStatusAsync(stepNodeId, ctx.Failed ? DeploymentActivityLogNodeStatus.Failed : DeploymentActivityLogNodeStatus.Success, ct).ConfigureAwait(false);
    }

    // === Health Check ===

    protected override Task OnHealthCheckStartingAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogInfoAsync("Running health check", SystemSource, ct, stepNodeId);
    }

    protected override Task OnHealthCheckTargetResultAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        if (ctx.HealthCheckHealthy == true)
            return LogInfoAsync($"Health check passed for {ctx.MachineName}: {ctx.HealthCheckDetail}", ctx.MachineName, ct, stepNodeId);

        return LogWarningAsync($"Health check failed for {ctx.MachineName}: {ctx.HealthCheckDetail}", ctx.MachineName, ct, stepNodeId);
    }

    protected override Task OnHealthCheckCompletedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);
        var healthy = ctx.HealthCheckHealthyCount;
        var unhealthy = ctx.HealthCheckUnhealthyCount;

        if (unhealthy == 0)
            return LogInfoAsync($"Health check completed: all {healthy} target(s) healthy", SystemSource, ct, stepNodeId);

        return LogWarningAsync($"Health check completed: {healthy} healthy, {unhealthy} unhealthy", SystemSource, ct, stepNodeId);
    }

    // === Actions (pre-execution) ===

    protected override Task OnActionManuallyExcludedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogInfoAsync($"Action \"{ctx.ActionName}\" was manually excluded from this deployment", SystemSource, ct, stepNodeId);
    }

    protected override Task OnActionSkippedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogWarningAsync(ctx.ActionEligibility?.Message ?? $"Action \"{ctx.ActionName}\" skipped", SystemSource, ct, stepNodeId);
    }

    protected override Task OnActionNoHandlerAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogWarningAsync($"No handler found for action type \"{ctx.ActionType}\", skipping", SystemSource, ct, stepNodeId);
    }

    protected override Task OnActionCapabilityFilteredAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogWarningAsync($"Action \"{ctx.ActionName}\" skipped on target \"{ctx.MachineName}\": {ctx.Message}", SystemSource, ct, stepNodeId);
    }

    protected override Task OnActionRunningAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);
        var suffix = string.IsNullOrWhiteSpace(ctx.MachineName) ? "" : $" on {ctx.MachineName}";

        return LogInfoAsync($"Running action \"{ctx.ActionName}\"{suffix}", SystemSource, ct, stepNodeId);
    }

    protected override Task OnActionPreparationFailedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogErrorAsync($"Failed to prepare action \"{ctx.ActionName}\": {ctx.Error}", SystemSource, ct, stepNodeId);
    }

    protected override Task OnActionPreparationWarningAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogWarningAsync(ctx.Message, SystemSource, ct, stepNodeId);
    }

    protected override Task OnActionPreparationNoteAsync(DeploymentEventContext ctx, CancellationToken ct) => LogInfoAsync(ctx.Message, SystemSource, ct, LookupStepNode(ctx.StepDisplayOrder));

    // === Actions (execution) ===

    protected override async Task OnActionExecutingAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);
        var actionActivityName = ActivityNodeNames.ForAction(ctx.MachineName);
        var node = await CreateActivityNodeAsync(stepNodeId, actionActivityName, DeploymentActivityLogNodeType.Action, DeploymentActivityLogNodeStatus.Running, ctx.ActionSortOrder, ct).ConfigureAwait(false);
        _actionNodes[(ctx.StepDisplayOrder, ctx.MachineName, ctx.ActionSortOrder)] = node?.Id;
    }

    protected override async Task OnActionSucceededAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var actionNodeId = LookupActionNode(ctx.StepDisplayOrder, ctx.MachineName, ctx.ActionSortOrder);

        await LogInfoAsync($"Successfully finished \"{ctx.ActionName}\" on {ctx.MachineName} (exit code {ctx.ExitCode})", ctx.MachineName, ct, actionNodeId).ConfigureAwait(false);
        await UpdateActivityNodeStatusAsync(actionNodeId, DeploymentActivityLogNodeStatus.Success, ct).ConfigureAwait(false);
    }

    protected override async Task OnOutputVariablesCapturedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        RefreshSensitiveMasker(ctx.SensitiveOutputValues);

        if (ctx.OutputVariableNames == null || ctx.OutputVariableNames.Count == 0) return;

        var actionNodeId = LookupActionNode(ctx.StepDisplayOrder, ctx.MachineName, ctx.ActionSortOrder);

        foreach (var name in ctx.OutputVariableNames)
            await LogInfoAsync($"Output variable: #{{{name}}}", ctx.MachineName, ct, actionNodeId).ConfigureAwait(false);
    }

    protected override async Task OnActionFailedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var actionNodeId = LookupActionNode(ctx.StepDisplayOrder, ctx.MachineName, ctx.ActionSortOrder);

        await LogErrorAsync(ctx.Error, ctx.MachineName, ct, actionNodeId).ConfigureAwait(false);
        await UpdateActivityNodeStatusAsync(actionNodeId, DeploymentActivityLogNodeStatus.Failed, ct).ConfigureAwait(false);
    }

    // === Script Output ===

    // Live (incremental) script output — persisted to the task log as it streams in, so a
    // long-running action shows progress instead of an empty "Running" node until completion.
    protected override Task OnScriptProgressReceivedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var actionNodeId = LookupActionNode(ctx.StepDisplayOrder, ctx.MachineName, ctx.ActionSortOrder);

        return PersistScriptChunkAsync(ctx.ScriptOutputChunk, ctx.MachineName, actionNodeId, ct);
    }

    protected override Task OnScriptOutputReceivedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        if (ctx.SensitiveOutputValues is { Count: > 0 })
            RefreshSensitiveMasker(ctx.SensitiveOutputValues);

        var actionNodeId = LookupActionNode(ctx.StepDisplayOrder, ctx.MachineName, ctx.ActionSortOrder);

        return PersistScriptOutputAsync(ctx.ScriptResult, ctx.MachineName, actionNodeId, ct);
    }

    // === Guided Failure ===

    protected override Task OnGuidedFailurePromptAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogWarningAsync($"Guided failure: action \"{ctx.ActionName}\" failed on {ctx.MachineName}. Waiting for manual intervention — {ctx.Error}", SystemSource, ct, stepNodeId);
    }

    protected override Task OnGuidedFailureResolvedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogInfoAsync($"Guided failure resolved: {ctx.GuidedFailureResolution}", SystemSource, ct, stepNodeId);
    }

    // === Manual Intervention ===

    protected override Task OnManualInterventionPromptAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        return LogInfoAsync($"Manual intervention required for action \"{ctx.ActionName}\". Waiting for user response", SystemSource, ct, stepNodeId);
    }

    protected override async Task OnManualInterventionResolvedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        var stepNodeId = LookupStepNode(ctx.StepDisplayOrder);

        await LogInfoAsync($"Manual intervention resolved: {ctx.GuidedFailureResolution}", SystemSource, ct, stepNodeId).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(ctx.InterruptionAdministratorOverrideBy)) return;

        await LogWarningAsync($"Manual intervention \"{ctx.ActionName}\" was resolved via administrator override by {ctx.InterruptionAdministratorOverrideBy} on behalf of its responsible team(s)", SystemSource, ct, stepNodeId).ConfigureAwait(false);
    }

    // === Cancellation / Pause ===

    protected override async Task OnDeploymentCancelledAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        await LogWarningAsync(Ctx.TaskDisplayName == null ? "Deployment was cancelled" : "Task was cancelled", SystemSource, ct).ConfigureAwait(false);
        await FlushLogWriterAsync(ct).ConfigureAwait(false);
        await UpdateActivityNodeStatusAsync(_taskNodeId, DeploymentActivityLogNodeStatus.Failed, ct).ConfigureAwait(false);
    }

    protected override Task OnDeploymentPausedAsync(DeploymentEventContext ctx, CancellationToken ct) => LogInfoAsync(PauseMessageOf(ctx), SystemSource, ct);

    // A pause with no interruption behind it must say what actually happened; otherwise the operator is told to resolve an interruption that will never appear.
    private static string PauseMessageOf(DeploymentEventContext ctx) => string.IsNullOrWhiteSpace(ctx.PauseReason) ? "Deployment paused — waiting for interruption to be resolved" : $"Deployment paused — {ctx.PauseReason}";

    // === Node Lookup ===

    private long? LookupStepNode(int stepDisplayOrder)
        => _stepNodes.GetValueOrDefault(stepDisplayOrder);

    private long? LookupActionNode(int stepDisplayOrder, string machine, int sortOrder)
        => _actionNodes.GetValueOrDefault((stepDisplayOrder, machine, sortOrder));

    // === Formatting ===

    private static string BuildStepActivityName(string stepName, int stepSortOrder, string stepType)
    {
        var name = stepName?.Trim();

        if (string.IsNullOrWhiteSpace(name))
            return $"Step {stepSortOrder}";

        if (name.StartsWith("Step ", StringComparison.OrdinalIgnoreCase))
            return name;

        return $"Step {stepSortOrder}: {name}";
    }

    // === Sensitive Value Masking ===

    private void InitializeSensitiveMasker()
    {
        RefreshSensitiveMasker();

        if (_masker.ValueCount > 0)
            Log.Debug("[Deploy] Initialized sensitive value masker with {Count} values for task {TaskId}", _masker.ValueCount, Ctx.ServerTaskId);
    }

    internal void RefreshSensitiveMasker(IEnumerable<string> additionalSensitiveValues = null)
    {
        lock (_maskerLock)
        {
            if (additionalSensitiveValues != null)
            {
                foreach (var value in additionalSensitiveValues)
                {
                    if (!string.IsNullOrWhiteSpace(value))
                        _additionalSensitiveValues.Add(value);
                }
            }

            _masker = new SensitiveValueMasker(CollectSensitiveValues().Concat(_additionalSensitiveValues));
        }
    }

    private IEnumerable<string> CollectSensitiveValues()
    {
        if (Ctx.Variables != null)
        {
            foreach (var v in Ctx.Variables)
            {
                if (v.IsSensitive) yield return v.Value;
            }
        }

        if (Ctx.AllTargetsContext != null)
        {
            foreach (var tc in Ctx.AllTargetsContext)
            {
                if (tc.EndpointVariables == null) continue;

                foreach (var v in tc.EndpointVariables)
                {
                    if (v.IsSensitive) yield return v.Value;
                }
            }
        }

        if (Ctx.Steps == null) yield break;

        foreach (var step in Ctx.Steps)
        {
            if (step?.Actions == null) continue;

            foreach (var action in step.Actions)
            {
                if (action?.Properties == null) continue;

                foreach (var prop in action.Properties)
                {
                    if (prop == null
                        || !SecretActionProperties.IsSecret(prop.PropertyName)
                        || string.IsNullOrWhiteSpace(prop.PropertyValue)
                        || SecretActionProperties.LooksEncrypted(prop.PropertyValue)
                        || SecretActionProperties.HoldsNoSecret(prop.PropertyValue))
                    {
                        continue;
                    }

                    foreach (var secret in ExtractActionPropertySecrets(prop.PropertyValue))
                        yield return secret;
                }
            }
        }
    }

    internal static IEnumerable<string> ExtractActionPropertySecrets(string value)
    {
        yield return value;

        if (!value.TrimStart().StartsWith('{') && !value.TrimStart().StartsWith('['))
            yield break;

        JsonNode root;
        try { root = JsonNode.Parse(value); }
        catch { yield break; }

        if (root is JsonObject obj)
        {
            foreach (var kvp in obj)
            {
                if (kvp.Value is JsonValue jv && jv.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                    yield return text;
            }
        }
        else if (root is JsonArray arr)
        {
            foreach (var item in arr.OfType<JsonObject>())
            {
                var entry = item.FirstOrDefault(p => string.Equals(p.Key, "Value", StringComparison.OrdinalIgnoreCase));
                if (entry.Value is JsonValue jv && jv.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                    yield return text;
            }
        }
    }

    private string MaskSensitiveValues(string text)
        => _masker?.Mask(text) ?? text;

    // === Persistence Helpers ===

    private Task LogInfoAsync(string message, string source, CancellationToken ct, long? nodeId = null)
        => PersistTaskLogAsync(ServerTaskLogCategory.Info, message, source, nodeId ?? _taskNodeId, ct);

    private Task LogWarningAsync(string message, string source, CancellationToken ct, long? nodeId = null)
        => PersistTaskLogAsync(ServerTaskLogCategory.Warning, message, source, nodeId ?? _taskNodeId, ct);

    private Task LogErrorAsync(string message, string source, CancellationToken ct, long? nodeId = null)
        => PersistTaskLogAsync(ServerTaskLogCategory.Error, message, source, nodeId ?? _taskNodeId, ct);

    private async Task<ActivityLog> CreateActivityNodeAsync(long? parentId, string name, DeploymentActivityLogNodeType nodeType, DeploymentActivityLogNodeStatus status, int sortOrder, CancellationToken ct)
    {
        try
        {
            return await _logWriter.AddActivityNodeAsync(Ctx.ServerTaskId, parentId, name, nodeType, status, sortOrder, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Deploy] Failed to create activity log node: {Name}", name);
            return null;
        }
    }

    private async Task PersistTaskLogAsync(ServerTaskLogCategory category, string message, string source, long? activityNodeId, CancellationToken ct)
    {
        try
        {
            var maskedMessage = MaskSensitiveValues(message);
            await WriteInSequenceAsync(token => CommitAsync(1, null,
                firstSequence => _logWriter.AddLogAsync(Ctx.ServerTaskId, firstSequence, category, maskedMessage, source, activityNodeId, DateTimeOffset.UtcNow, token)), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Deploy] Failed to persist task log entry");
        }
    }

    private async Task PersistScriptChunkAsync(IReadOnlyList<ScriptOutputLine> chunk, string source, long? activityNodeId, CancellationToken ct, bool finalOutput = false)
    {
        if (chunk == null || chunk.Count == 0) return;

        // A live failure must reach the producer so it can retain the unacknowledged suffix.
        // At completion we have the last copy. Retry each failed batch once, then try the tail.
        using var recovery = finalOutput ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        var recovering = false;
        foreach (var batch in chunk.Where(line => !line.Committed).Chunk(MaxLogWriteBatchSize))
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    await PersistBatchAsync(batch, source, activityNodeId, recovery?.Token ?? ct).ConfigureAwait(false);
                    if (recovering)
                    {
                        recovery.CancelAfter(Timeout.InfiniteTimeSpan);
                        recovering = false;
                    }
                    break;
                }
                catch (Exception ex) when (finalOutput)
                {
                    if (recovery.IsCancellationRequested)
                    {
                        Log.Warning(ex, "[Deploy] Stopped saving remaining output for task {TaskId}", Ctx.ServerTaskId);
                        return;
                    }

                    // Bound consecutive failures to one extra timeout across all remaining batches.
                    if (!recovering)
                    {
                        recovery.CancelAfter(LogWriteTimeout);
                        recovering = true;
                    }
                    if (attempt == 1)
                        Log.Warning(ex, "[Deploy] Could not confirm {Count} script output lines for task {TaskId} after retry", batch.Length, Ctx.ServerTaskId);
                }
            }
        }
    }

    private Task PersistBatchAsync(IReadOnlyList<ScriptOutputLine> batch, string source, long? activityNodeId, CancellationToken ct)
        => WriteInSequenceAsync(token =>
        {
            var remaining = batch.Where(line => !line.Committed).ToList();
            if (remaining.Count == 0) return Task.CompletedTask;

            return CommitAsync(remaining.Count, remaining, async firstSequence =>
            {
                var entries = remaining.Select((line, index) => new ServerTaskLogWriteEntry
                {
                    Category = line.IsStdErr ? ServerTaskLogCategory.Error : ServerTaskLogCategory.Info,
                    MessageText = MaskSensitiveValues(line.Text),
                    Source = source,
                    OccurredAt = DateTimeOffset.UtcNow,
                    SequenceNumber = firstSequence + index,
                    ActivityNodeId = activityNodeId
                }).ToList();

                if (_logWriter is DeploymentLogWriter concreteWriter)
                {
                    await concreteWriter.CommitLogsAsync(Ctx.ServerTaskId, entries, token).ConfigureAwait(false);
                }
                else
                {
                    await _logWriter.AddLogsAsync(Ctx.ServerTaskId, entries, token).ConfigureAwait(false);
                    await _logWriter.FlushAsync(token).ConfigureAwait(false);
                }
            });
        }, ct);

    private async Task PersistScriptOutputAsync(ScriptExecutionResult execResult, string source, long? activityNodeId, CancellationToken ct)
    {
        // Output already streamed live (line-by-line) while the script ran — skip the bulk persist
        // so those lines are not duplicated.
        if (execResult == null || execResult.OutputStreamed) return;

        var chunk = execResult.UnacknowledgedOutput;
        if (chunk == null)
        {
            var hasLogs = execResult.LogLines is { Count: > 0 };
            var hasStderr = execResult.StderrLines is { Count: > 0 };
            if (!hasLogs && !hasStderr) return;

            chunk = BuildFallbackOutputChunk(execResult.LogLines, execResult.StderrLines);
        }

        await PersistScriptChunkAsync(chunk, source, activityNodeId, ct, finalOutput: true).ConfigureAwait(false);
    }

    private static List<ScriptOutputLine> BuildFallbackOutputChunk(List<string> logLines, List<string> stderrLines)
    {
        var logs = logLines ?? new List<string>();
        var stderr = stderrLines ?? new List<string>();

        if (stderr.Count == 0)
            return logs.Select(line => new ScriptOutputLine(line, IsStdErr: false)).ToList();

        if (logs.Count == 0)
            return stderr.Select(line => new ScriptOutputLine(line, IsStdErr: true)).ToList();

        var stderrRemaining = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var errLine in stderr)
            stderrRemaining[errLine] = stderrRemaining.GetValueOrDefault(errLine) + 1;

        // Match from the end so identical lines appearing in both stdout and stderr (e.g. blank lines)
        // classify only the trailing stderr occurrence(s) as Error rather than misclassifying stdout.
        var isStdErr = new bool[logs.Count];
        for (var i = logs.Count - 1; i >= 0; i--)
        {
            var line = logs[i];
            if (stderrRemaining.TryGetValue(line, out var remaining) && remaining > 0)
            {
                isStdErr[i] = true;
                stderrRemaining[line] = remaining - 1;
            }
        }

        var result = new List<ScriptOutputLine>(logs.Count + stderr.Count);
        for (var i = 0; i < logs.Count; i++)
            result.Add(new ScriptOutputLine(logs[i], isStdErr[i]));

        // Append any stderr lines not present in LogLines (e.g. strategies returning disjoint stdout/stderr).
        foreach (var errLine in stderr)
        {
            if (stderrRemaining.TryGetValue(errLine, out var remaining) && remaining > 0)
            {
                result.Add(new ScriptOutputLine(errLine, IsStdErr: true));
                stderrRemaining[errLine] = remaining - 1;
            }
        }

        return result;
    }

    // A log tail advances by sequence number. Allocate and commit in the
    // same order so concurrent targets cannot make a poll skip a late batch.
    private async Task WriteInSequenceAsync(Func<CancellationToken, Task> write, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(LogWriteTimeout);
        await _logWrites.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            if (_committedSequence == null || _pendingWrite != null)
            {
                _committedSequence = await _logWriter.GetLastLogSequenceAsync(Ctx.ServerTaskId, timeout.Token).ConfigureAwait(false);
                _pendingWrite?.Acknowledge(_committedSequence.Value);

                _pendingWrite = null;
            }

            await write(timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            _logWrites.Release();
        }
    }

    private async Task CommitAsync(int count, IReadOnlyList<ScriptOutputLine> lines, Func<long, Task> write)
    {
        var firstSequence = _committedSequence.Value + 1;
        var pending = new PendingLogWrite(firstSequence + count - 1, lines);
        _pendingWrite = pending;

        await write(firstSequence).ConfigureAwait(false);

        _committedSequence = pending.LastSequence;
        pending.Acknowledge(pending.LastSequence);
        _pendingWrite = null;
    }

    private async Task FlushLogWriterAsync(CancellationToken ct)
    {
        try
        {
            await _logWriter.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Deploy] Failed to flush task logs for task {TaskId}", Ctx.ServerTaskId);
        }
    }

    private async Task UpdateActivityNodeStatusAsync(long? nodeId, DeploymentActivityLogNodeStatus status, CancellationToken ct)
    {
        if (nodeId == null) return;

        try
        {
            await _logWriter.UpdateActivityNodeStatusAsync(nodeId.Value, status, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);

            _live?.Changed(LiveTopic.ServerTask(Ctx.ServerTaskId));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Deploy] Failed to update activity node status for node {NodeId}", nodeId);
        }
    }
}
