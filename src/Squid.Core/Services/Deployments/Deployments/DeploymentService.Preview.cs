using System.Text.Json;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Planning;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Validation;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.Deployments.Deployments;

public partial class DeploymentService
{
    public async Task<DeploymentPreviewResult> PreviewDeploymentAsync(DeploymentRequestPayload deploymentRequestPayload, CancellationToken cancellationToken = default)
    {
        return await PreviewInternalAsync(deploymentRequestPayload, DeploymentValidationStage.Precheck, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DeploymentPreviewResult> PreviewInternalAsync(
        DeploymentRequestPayload deploymentRequestPayload, DeploymentValidationStage stage, CancellationToken cancellationToken,
        SuccessfulTriggerDeployment baseline = null)
    {
        var normalizedPayload = NormalizeRequestPayload(deploymentRequestPayload);
        var context = BuildValidationContext(normalizedPayload, baseline?.ProcessSnapshotId);
        var result = new DeploymentPreviewResult();
        var blockingReasons = new List<string>();

        Log.Information("Building deployment preview for release {ReleaseId} and environment {EnvironmentId}", context.ReleaseId, context.EnvironmentId);

        var release = await _releaseDataProvider.GetReleaseByIdAsync(context.ReleaseId, cancellationToken).ConfigureAwait(false);

        if (release == null)
        {
            blockingReasons.Add($"Release {context.ReleaseId} not found.");
            return FinalizePreview(result, blockingReasons);
        }

        if (baseline != null && (baseline.ReleaseId != release.Id || context.SpecificMachineIds.Count != 1))
            throw new TriggerActionRejectedException("Auto-deploy requires the baseline release and exactly one target machine.");

        var environment = await _environmentDataProvider
            .GetEnvironmentByIdAsync(context.EnvironmentId, cancellationToken).ConfigureAwait(false);

        if (environment == null)
        {
            blockingReasons.Add($"Environment {context.EnvironmentId} not found.");
            return FinalizePreview(result, blockingReasons);
        }

        var machines = await _machineDataProvider
            .GetMachinesByFilterAsync([context.EnvironmentId], [], cancellationToken).ConfigureAwait(false);

        // Select via the SAME primitive the real deployment uses (DeploymentTargetFinder), so
        // preview's specific/excluded filtering can never diverge from what actually deploys.
        var selection = new DeploymentTargetFinder.DeploymentMachineSelection
        {
            SpecificMachineIds = context.SpecificMachineIds,
            ExcludedMachineIds = context.ExcludedMachineIds
        };

        var selectedMachines = DeploymentTargetFinder.ApplyMachineSelection(machines, selection);

        if (baseline != null)
            selectedMachines = selectedMachines.Where(machine => machine.SpaceId == release.SpaceId
                && DeploymentTargetTriggerHandler.IsAvailable(machine)).ToList();

        // Apply the SAME transient-target eligibility the deployment pipeline applies
        // (phase 4 -> TransientDeploymentTargetEvaluator), so preview's available targets are
        // exactly the targets a real deployment would keep. Unavailable/unhealthy machines are
        // excluded here, never counted as "available".
        var project = await _projectDataProvider.GetProjectByIdAsync(release.ProjectId, cancellationToken).ConfigureAwait(false);

        // Scope the transient-target policy to the targets the deployment's steps would
        // actually use (matching at least one step role), exactly as the pipeline does.
        // An unavailable target in the environment that no step targets must NOT block the
        // deployment — it is not a deployment target for this release. (The plan built
        // below role-matches per step; this applies the same gate up front.)
        var snapshotId = baseline?.ProcessSnapshotId ?? release.ProjectDeploymentProcessSnapshotId;
        List<DeploymentStepDto> steps = null;

        try
        {
            if (snapshotId > 0)
            {
                var snapshot = await _deploymentSnapshotService.LoadProcessSnapshotAsync(snapshotId, cancellationToken).ConfigureAwait(false);
                steps = ProcessSnapshotStepConverter.Convert(snapshot);
            }
        }
        catch (Exception ex) when (baseline != null && ex is (ArgumentNullException or InvalidDataException or JsonException))
        {
            throw new TriggerActionRejectedException("The baseline deployment does not have a replayable process snapshot.");
        }

        var requiredRoles = steps == null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : DeploymentTargetFinder.CollectAllTargetRoles(steps, _actionHandlerRegistry.ResolveScope);
        var eligibility = TransientDeploymentTargetEvaluator.ApplyProjectPolicy(selectedMachines, requiredRoles, project?.DeploymentSettingsJson);

        result.ExcludedTargets = eligibility.Skipped.Concat(eligibility.FailedUnavailable).Select(MapMachineTarget).ToList();

        if (eligibility.FailedUnavailable.Count > 0)
            blockingReasons.Add($"{eligibility.FailedUnavailable.Count} deployment target(s) are unavailable and the project's Transient Deployment Targets policy is 'Fail deployment': {string.Join(", ", eligibility.FailedUnavailable.Select(m => m.Name))}.");

        await PopulateLifecycleValidationAsync(result, release, context, blockingReasons, cancellationToken).ConfigureAwait(false);

        var planBlockingReasons = new List<string>();

        await PopulateStepsAndBlockersFromPlanAsync(result, release, context, eligibility.Kept, planBlockingReasons,
            snapshotId, steps, baseline != null, cancellationToken).ConfigureAwait(false);

        var ruleReport = await _deploymentValidationOrchestrator.ValidateAsync(stage, context, cancellationToken).ConfigureAwait(false);

        blockingReasons.AddRange(ruleReport.Issues.Where(issue => issue.IsBlocking).Select(issue => issue.Message));
        blockingReasons.AddRange(planBlockingReasons);

        return FinalizePreview(result, blockingReasons);
    }

    // ---------- planner adapter ------------------------------------------

    private async Task PopulateStepsAndBlockersFromPlanAsync(
        DeploymentPreviewResult result,
        Persistence.Entities.Deployments.Release release,
        DeploymentValidationContext context,
        List<Persistence.Entities.Deployments.Machine> eligibleMachines,
        List<string> blockingReasons,
        int snapshotId, List<DeploymentStepDto> steps, bool isTargetAutoDeploy, CancellationToken cancellationToken)
    {
        DeploymentPlan plan;

        try
        {
            plan = await BuildPlanAsync(release, context, eligibleMachines, snapshotId, steps, isTargetAutoDeploy, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to build deployment plan for release {ReleaseId}", release.Id);
            blockingReasons.Add($"Deployment process preview failed: {ex.Message}");
            return;
        }

        if (isTargetAutoDeploy)
        {
            if (!plan.Steps.Any(step => step.Status == PlannedStepStatus.Applicable))
                throw new TriggerActionRejectedException("No runnable target action applies to the machine in the baseline process.");

            context.ApplicableActionIds = plan.Steps.SelectMany(step => step.Status == PlannedStepStatus.NoMatchingTargets
                ? step.Actions.Where(action => action.IsStepLevel) : step.Actions).Select(action => action.ActionId).ToHashSet();
        }

        var healthByMachineId = eligibleMachines.ToDictionary(m => m.Id, m => m.HealthStatus.ToString());

        result.Steps = plan.Steps.Select(MapPlannedStep).ToList();
        result.CandidateTargets = plan.CandidateTargets.Select(target => MapPlannedTargetWithHealth(target, healthByMachineId)).ToList();
        result.AvailableMachineCount = result.CandidateTargets.Count;

        blockingReasons.AddRange(plan.BlockingReasons.Select(reason => reason.Message));

        AddNoHealthyTargetsBlockerIfNeeded(result, blockingReasons);
    }

    // Mirrors the deployment pipeline's "No target machines found" failure (phase 4): if a step
    // genuinely needs targets (has roles, not run-on-server/step-level) but matched none, AND
    // targets were excluded by health, the real deployment would fail — so the preview blocks too.
    internal static void AddNoHealthyTargetsBlockerIfNeeded(DeploymentPreviewResult result, List<string> blockingReasons)
    {
        var stepNeedsTargetsButHasNone = result.Steps.Any(step =>
            step.IsApplicable && !step.IsRunOnServer && !step.IsStepLevelOnly && step.RequiredRoles.Count > 0 && step.MatchedTargets.Count == 0);

        if (stepNeedsTargetsButHasNone && result.ExcludedTargets.Count > 0)
            blockingReasons.Add($"No healthy deployment targets are available — {result.ExcludedTargets.Count} matching target(s) were excluded as unavailable or unhealthy.");
    }

    private static DeploymentPreviewTargetResult MapPlannedTargetWithHealth(PlannedTarget target, IReadOnlyDictionary<int, string> healthByMachineId) => new()
    {
        MachineId = target.MachineId,
        MachineName = target.MachineName,
        Roles = target.Roles.ToList(),
        HealthStatus = healthByMachineId.TryGetValue(target.MachineId, out var health) ? health : string.Empty
    };

    private static DeploymentPreviewTargetResult MapMachineTarget(Persistence.Entities.Deployments.Machine machine) => new()
    {
        MachineId = machine.Id,
        MachineName = machine.Name,
        Roles = DeploymentTargetFinder.ParseRoles(machine.Roles).ToList(),
        HealthStatus = machine.HealthStatus.ToString()
    };

    private Task<DeploymentPlan> BuildPlanAsync(
        Persistence.Entities.Deployments.Release release,
        DeploymentValidationContext context,
        List<Persistence.Entities.Deployments.Machine> selectedMachines,
        int snapshotId, List<DeploymentStepDto> steps, bool isTargetAutoDeploy,
        CancellationToken cancellationToken)
    {
        if (steps == null)
            throw new InvalidOperationException($"Release {release.Id} has no deployment process snapshot.");

        var targetContexts = BuildPreviewTargetContexts(selectedMachines);

        var request = new DeploymentPlanRequest
        {
            Mode = PlanMode.Preview,
            ReleaseId = release.Id,
            EnvironmentId = context.EnvironmentId,
            ChannelId = release.ChannelId,
            DeploymentProcessSnapshotId = snapshotId,
            Steps = steps,
            Variables = Array.Empty<VariableDto>(),
            TargetContexts = targetContexts,
            SkipActionIds = context.SkipActionIds,
            IsTargetAutoDeploy = isTargetAutoDeploy
        };

        return _deploymentPlanner.PlanAsync(request, cancellationToken);
    }

    private List<DeploymentTargetContext> BuildPreviewTargetContexts(List<Persistence.Entities.Deployments.Machine> machines)
    {
        return machines.Select(BuildPreviewTargetContext).ToList();
    }

    private DeploymentTargetContext BuildPreviewTargetContext(Persistence.Entities.Deployments.Machine machine)
    {
        var style = CommunicationStyleParser.Parse(machine.Endpoint);

        return new DeploymentTargetContext
        {
            Machine = machine,
            CommunicationStyle = style,
            Transport = _transportRegistry.Resolve(style),
            EndpointContext = new EndpointContext { EndpointJson = machine.Endpoint ?? string.Empty }
        };
    }

    // ---------- plan -> preview mapping ----------------------------------

    internal static DeploymentPreviewStepResult MapPlannedStep(PlannedStep step)
    {
        var result = new DeploymentPreviewStepResult
        {
            StepId = step.StepId,
            StepOrder = step.StepOrder,
            StepName = step.StepName,
            IsDisabled = step.Status == PlannedStepStatus.Disabled,
            RequiredRoles = step.RequiredRoles.ToList(),
            RunnableActionIds = step.Actions.Select(a => a.ActionId).ToList()
        };

        ApplyStatusToPreviewStep(step, result);

        return result;
    }

    private static void ApplyStatusToPreviewStep(PlannedStep step, DeploymentPreviewStepResult result)
    {
        switch (step.Status)
        {
            case PlannedStepStatus.Applicable:
                result.IsApplicable = true;
                result.MatchedTargets = step.MatchedTargets.Select(MapPlannedTarget).ToList();
                return;

            case PlannedStepStatus.StepLevelOnly:
                result.IsApplicable = true;
                result.IsStepLevelOnly = true;
                return;

            case PlannedStepStatus.RunOnServer:
                result.IsApplicable = true;
                result.IsRunOnServer = true;
                return;

            case PlannedStepStatus.NoMatchingTargets:
                result.IsApplicable = true;
                result.Reason = step.StatusMessage;
                return;

            case PlannedStepStatus.Disabled:
                result.Reason = step.StatusMessage;
                return;

            case PlannedStepStatus.NoRunnableActions:
            case PlannedStepStatus.ConditionNotMet:
            default:
                result.Reason = step.StatusMessage;
                return;
        }
    }

    private static DeploymentPreviewTargetResult MapPlannedTarget(PlannedTarget target) => new()
    {
        MachineId = target.MachineId,
        MachineName = target.MachineName,
        Roles = target.Roles.ToList()
    };

    // ---------- finalize / lifecycle / selection -------------------------

    private static DeploymentPreviewResult FinalizePreview(DeploymentPreviewResult result, List<string> blockingReasons)
    {
        result.BlockingReasons = blockingReasons.Where(reason => !string.IsNullOrWhiteSpace(reason)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        result.CanDeploy = result.BlockingReasons.Count == 0;

        return result;
    }

    private async Task PopulateLifecycleValidationAsync(DeploymentPreviewResult result, Persistence.Entities.Deployments.Release release, DeploymentValidationContext context, List<string> blockingReasons, CancellationToken cancellationToken)
    {
        try
        {
            var lifecycle = await _lifecycleResolver
                .ResolveLifecycleAsync(release.ProjectId, release.ChannelId, cancellationToken).ConfigureAwait(false);

            result.LifecycleId = lifecycle.Id;

            var progression = await _progressionEvaluator
                .EvaluateProgressionForReleaseAsync(lifecycle.Id, release.Id, cancellationToken).ConfigureAwait(false);

            result.AllowedEnvironmentIds = progression.AllowedEnvironmentIds;

            if (progression.AllowedEnvironmentIds.Contains(context.EnvironmentId))
                return;

            var allowedText = progression.AllowedEnvironmentIds.Count == 0
                ? "<none>"
                : string.Join(", ", progression.AllowedEnvironmentIds);

            blockingReasons.Add(
                $"Environment {context.EnvironmentId} is not allowed by lifecycle {lifecycle.Id} progression. Allowed: {allowedText}.");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Lifecycle validation failed for release {ReleaseId} and environment {EnvironmentId}", context.ReleaseId, context.EnvironmentId);
            blockingReasons.Add($"Lifecycle validation failed: {ex.Message}");
        }
    }

    private static DeploymentRequestPayload NormalizeRequestPayload(DeploymentRequestPayload payload)
    {
        payload ??= new DeploymentRequestPayload();

        var queueTime = NormalizeUtc(payload.QueueTime);
        var queueTimeExpiry = NormalizeUtc(payload.QueueTimeExpiry);

        return new DeploymentRequestPayload
        {
            ReleaseId = payload.ReleaseId,
            EnvironmentId = payload.EnvironmentId,
            Name = payload.Name,
            Comments = payload.Comments,
            ForcePackageDownload = payload.ForcePackageDownload,
            ForcePackageRedeployment = payload.ForcePackageRedeployment,
            UseGuidedFailure = payload.UseGuidedFailure,
            QueueTime = queueTime,
            QueueTimeExpiry = queueTimeExpiry,
            FormValues = payload.FormValues ?? new Dictionary<string, string>(),
            SpecificMachineIds = NormalizePositiveIds(payload.SpecificMachineIds).OrderBy(id => id).ToList(),
            ExcludedMachineIds = NormalizePositiveIds(payload.ExcludedMachineIds).OrderBy(id => id).ToList(),
            SkipActionIds = NormalizePositiveIds(payload.SkipActionIds).OrderBy(id => id).ToList()
        };
    }

    private static DeploymentValidationContext BuildValidationContext(DeploymentRequestPayload payload, int? processSnapshotId)
    {
        return new DeploymentValidationContext
        {
            ReleaseId = payload.ReleaseId,
            EnvironmentId = payload.EnvironmentId,
            ProcessSnapshotId = processSnapshotId,
            QueueTime = payload.QueueTime,
            QueueTimeExpiry = payload.QueueTimeExpiry,
            SpecificMachineIds = NormalizePositiveIds(payload.SpecificMachineIds),
            ExcludedMachineIds = NormalizePositiveIds(payload.ExcludedMachineIds),
            SkipActionIds = NormalizePositiveIds(payload.SkipActionIds)
        };
    }

}
