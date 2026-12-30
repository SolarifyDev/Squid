using Squid.Core.Services.DeploymentExecution.Planning;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Planning.Exceptions;
using Squid.Core.Services.DeploymentExecution.Validation;
using Squid.Message.Hardening;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

/// <summary>
/// Builds a <see cref="DeploymentPlan"/> from the current <see cref="DeploymentTaskContext"/>
/// and stashes it on <see cref="DeploymentTaskContext.Plan"/> for consumption by later phases.
///
/// <para>
/// Runs at order 460 — after <see cref="PrepareTargetsPhase"/> (400) has resolved
/// <c>DeploymentTargetContext.Transport</c> for every candidate target, after
/// <see cref="AnnounceSetupPhase"/> (450) has emitted setup lifecycle events, and before
/// <see cref="ExecuteStepsPhase"/> (500) walks the steps.
/// </para>
///
/// <para>
/// Phase 6c-i (shadow mode): the planner is invoked in <see cref="PlanMode.Preview"/> so it
/// never throws on blockers. The plan is stashed on <see cref="DeploymentTaskContext.Plan"/>
/// for consumption by later phases.
/// </para>
///
/// <para>
/// Phase 6c-iii Tier 2 (per-dispatch filtering): <see cref="ExecuteStepsPhase"/> now reads
/// <c>ctx.Plan.Steps</c> and skips any (action × target) dispatch whose
/// <c>PlannedTargetDispatch.Validation.IsValid</c> is <c>false</c>, emitting an
/// <c>ActionCapabilityFilteredEvent</c> instead of letting the renderer crash. This is a
/// non-breaking, graceful skip — unsupported dispatches are silently filtered rather than
/// causing deployment failure.
/// </para>
///
/// <para>
/// Tier 1 (future): switch this phase to <see cref="PlanMode.Execute"/> so blocker
/// detection short-circuits the deployment <em>before</em> any action runs. This changes
/// deployment success/failure semantics and requires its own rollout strategy.
/// </para>
///
/// <para>
/// Skipped entirely when <see cref="DeploymentTaskContext.IsServerOnlyDeployment"/> is set —
/// there are no target-level dispatches to plan in that case.
/// </para>
/// </summary>
public sealed class PlanDeploymentPhase(IDeploymentPlanner planner) : IDeploymentPipelinePhase
{
    public int Order => 460;

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        if (ShouldSkip(ctx))
            return;

        var request = BuildPlanRequest(ctx);

        ctx.Plan = await planner.PlanAsync(request, ct).ConfigureAwait(false);

        if (request.IsTargetAutoDeploy && !ctx.Plan.Steps.Any(step => step.Status == PlannedStepStatus.Applicable))
            throw new DeploymentTargetException("No runnable target action applies to the saved machine.", ctx.Deployment.Id);

        EnforceCapabilityStrict(ctx.Plan);
    }

    /// <summary>
    /// Capability enforcement (Rule 11), strict mode only: fail the deployment
    /// PRE-FLIGHT (before any step runs) when the plan contains a known
    /// capability mismatch. Scoped to <see cref="PlanBlockingReasonCodes.CapabilityViolation"/>
    /// — other blockers (no matching targets, unresolved transport) are a
    /// separate concern and never escalated by this toggle. off/warn never throw
    /// here; they let <see cref="ExecuteStepsPhase"/> skip the incompatible
    /// (action × target) at dispatch time.
    /// </summary>
    private static void EnforceCapabilityStrict(DeploymentPlan plan)
    {
        if (CapabilityEnforcement.ResolveMode() != EnforcementMode.Strict) return;

        var capabilityBlockers = plan.BlockingReasons
            .Where(b => b.Code == PlanBlockingReasonCodes.CapabilityViolation)
            .ToList();

        if (capabilityBlockers.Count == 0) return;

        throw new DeploymentPlanValidationException(plan with { BlockingReasons = capabilityBlockers });
    }

    private static bool ShouldSkip(DeploymentTaskContext ctx)
    {
        if (ctx.TargetAutoDeployScope != null) return false;
        if (ctx.IsServerOnlyDeployment) return true;
        if (ctx.Steps == null || ctx.Steps.Count == 0) return true;

        return false;
    }

    private static DeploymentPlanRequest BuildPlanRequest(DeploymentTaskContext ctx) => new()
    {
        Mode = PlanMode.Preview,
        ApplyActionMachineRoles = ctx.ApplyActionMachineRoles,
        ReleaseId = ctx.Release?.Id ?? 0,
        EnvironmentId = ctx.ExecutionEnvironmentId,
        ChannelId = ctx.ExecutionChannelId ?? 0,
        DeploymentProcessSnapshotId = ctx.ProcessSnapshot?.Id ?? 0,
        Steps = ctx.Steps ?? [],
        Variables = ctx.Variables ?? new List<Message.Models.Deployments.Variable.VariableDto>(),
        TargetContexts = ctx.AllTargetsContext ?? new List<DeploymentTargetContext>(),
        // Forward manual skip exactly as the preview does (DeploymentService.BuildPlanAsync), so the
        // shadow plan filters skipped actions identically — otherwise ExecuteStepsPhase would run an
        // action the preview reported as skipped.
        SkipActionIds = ctx.Deployment?.DeploymentRequestPayload?.SkipActionIds?.ToHashSet() ?? new HashSet<int>(),
        IsTargetAutoDeploy = ctx.TargetAutoDeployScope != null,
        DeploymentId = ctx.Deployment?.Id ?? 0,
        ServerTaskId = ctx.ServerTaskId
    };
}
