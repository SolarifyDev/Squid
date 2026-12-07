using System.Text.Json;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.TargetAutoDeploy;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.DeploymentTargets;

public sealed class TargetAutoDeployExecutionPolicy(
    IRepository repository,
    ITriggerDeploymentHistory triggerHistory) : ITargetAutoDeployExecutionPolicy
{
    public async Task<TargetAutoDeployExecutionScope> ResolveAsync(
        ServerTask task, Deployment deployment, CancellationToken ct)
    {
        var run = await repository.QueryNoTracking<ProjectTriggerRun>(
                r => r.DeploymentId == deployment.Id && r.ActionType == ProjectTriggerActions.AutoDeploy)
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);

        if (run == null && deployment.MachineId == 0) return null;

        var payload = deployment.DeploymentRequestPayload;
        var plan = run?.ActionPlanJson == null ? null : JsonSerializer.Deserialize<TriggerActionPlan>(run.ActionPlanJson);

        if (run?.TaskId != task.Id || run.TriggerType != ProjectTriggerTypes.DeploymentTarget
            || plan?.MachineAvailabilityEventId is not > 0 || plan.BaselineDeploymentId is not > 0
            || deployment.MachineId <= 0 || plan.SpecificMachineIds is not [> 0]
            || payload.SpecificMachineIds is not [> 0] || payload.ExcludedMachineIds is { Count: > 0 }
            || plan.SpecificMachineIds[0] != deployment.MachineId || payload.SpecificMachineIds[0] != deployment.MachineId
            || plan.ReleaseId != deployment.ReleaseId || payload.ReleaseId != deployment.ReleaseId
            || plan.EnvironmentId != deployment.EnvironmentId || payload.EnvironmentId != deployment.EnvironmentId
            || plan.ChannelId != deployment.ChannelId || deployment.ProcessSnapshotId is not > 0
            || deployment.VariableSetSnapshotId is not > 0
            || !new HashSet<int>(plan.SkipActionIds ?? []).SetEquals(payload.SkipActionIds ?? [])
            || plan.UseGuidedFailure != payload.UseGuidedFailure)
            throw new DeploymentTargetException("The auto-deployment has no matching saved machine scope or baseline.", deployment.Id);

        var configuration = DeploymentTargetTriggerHandler.ReadConfiguration(run.ConfigurationJson);

        if (!DeploymentTargetTriggerHandler.MatchesEnvironment(configuration, deployment.EnvironmentId))
            throw new DeploymentTargetException("The saved environment is outside the auto-deployment scope.", deployment.Id);

        var currentBaseline = await triggerHistory.FindLatestSuccessfulAsync(
            deployment.SpaceId, deployment.ProjectId, deployment.EnvironmentId, ct: ct).ConfigureAwait(false);

        if (currentBaseline == null || currentBaseline.DeploymentId != plan.BaselineDeploymentId
            || currentBaseline.ProcessSnapshotId != deployment.ProcessSnapshotId
            || currentBaseline.VariableSetSnapshotId != deployment.VariableSetSnapshotId)
            throw new DeploymentTargetException("The environment deployment changed after this auto-deployment was queued.", deployment.Id);

        return new TargetAutoDeployExecutionScope((machine, currentDeployment) =>
            machine.Id == currentDeployment.MachineId
            && machine.SpaceId == currentDeployment.SpaceId
            && DeploymentTargetTriggerHandler.IsAvailable(machine)
            && DeploymentTargetFinder.ParseIds(machine.EnvironmentIds).Contains(currentDeployment.EnvironmentId)
            && DeploymentTargetTriggerHandler.MatchesTags(configuration, machine.Roles));
    }
}
