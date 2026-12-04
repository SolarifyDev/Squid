using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Deployments.Process.Action;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Previewers.Deployments;

/// <summary>
/// A step replacement's preview. For an AI agent, the action-spec check the step service runs before it writes (it compares the new actions
/// with the stored ones, so the message validators cannot), each refusal a <c>ValidationFailed</c> blocker on the same field the apply would
/// refuse; a plan's operations are the agent's own calls, so the caller's origin alone decides. For everyone, the environments the
/// replacement touches: those its actions are scoped to or excluded from, and those the stored actions are (the replacement removes their
/// scoping), answered for the plan service's protected-environment check.
/// </summary>
public sealed class UpdateDeploymentStepPreviewer(IDeploymentActionSpecCheck actionSpecCheck, ICallerOriginAccessor origin, IRepository repository) : OperationPreviewer<UpdateDeploymentStepCommand>
{
    protected override async Task<IReadOnlyCollection<int>> PreviewCommandAsync(UpdateDeploymentStepCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        preview.Blockers.AddRange(await AgentBlockersAsync(command, ct).ConfigureAwait(false));

        return await TouchedEnvironmentIdsAsync(command, ct).ConfigureAwait(false);
    }

    private async Task<List<PlanIssueDto>> AgentBlockersAsync(UpdateDeploymentStepCommand command, CancellationToken ct)
    {
        if (!origin.IsAiAgent || command.Step == null) return [];

        var errors = await actionSpecCheck.AgentErrorsAsync(command.Id, command.Step.Actions, DeploymentStepService.ActionsField, ct).ConfigureAwait(false);

        return errors.Select(e => new PlanIssueDto { Code = PlanIssueCodes.ValidationFailed, Field = e.Field, Message = e.Message }).ToList();
    }

    private async Task<IReadOnlyCollection<int>> TouchedEnvironmentIdsAsync(UpdateDeploymentStepCommand command, CancellationToken ct)
    {
        var posted = (command.Step?.Actions ?? []).Where(a => a != null).SelectMany(a => (a.Environments ?? []).Concat(a.ExcludedEnvironments ?? []));
        var stored = await StoredEnvironmentIdsAsync(command.Id, ct).ConfigureAwait(false);

        return posted.Concat(stored).Distinct().ToList();
    }

    private async Task<List<int>> StoredEnvironmentIdsAsync(int stepId, CancellationToken ct)
    {
        var actionIds = repository.QueryNoTracking<DeploymentAction>(a => a.StepId == stepId).Select(a => a.Id);
        var scoped = await repository.QueryNoTracking<ActionEnvironment>(e => actionIds.Contains(e.ActionId)).Select(e => e.EnvironmentId).ToListAsync(ct).ConfigureAwait(false);
        var excluded = await repository.QueryNoTracking<ActionExcludedEnvironment>(e => actionIds.Contains(e.ActionId)).Select(e => e.EnvironmentId).ToListAsync(ct).ConfigureAwait(false);

        return scoped.Concat(excluded).ToList();
    }
}
